using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using NinjaVideo.App.ViewModels;

namespace NinjaVideo.App;

public partial class MainWindow : Window
{
    private Point? _binDragStart;
    private MediaBinItemViewModel? _binDragItem;
    private CachedBinItemViewModel? _cacheDragItem;
    private Point? _transitionDragStart;
    private TrackHeaderViewModel? _resizingTrack;
    private double _trackResizeStartScreenY;
    private int _trackResizeStartHeight;
    private bool _forceClose;

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(DragDrop.DropEvent, OnFileDrop);
        DragDrop.SetAllowDrop(this, true);

        Timeline.AssetDropped += (assetId, trackId, dropTime) =>
        {
            ViewModel?.InsertAssetAt(assetId, trackId, dropTime);
        };
        Timeline.CachedPathDropped += (path, trackId, dropTime) =>
        {
            ViewModel?.ImportPathAndInsertAt(path, trackId, dropTime);
        };

        Timeline.SizeChanged += (_, e) =>
        {
            if (ViewModel is not null)
            {
                if (e.NewSize.Width > 0)
                    ViewModel.TimelineViewportWidth = e.NewSize.Width;
                if (e.NewSize.Height > 0)
                    ViewModel.TimelineViewportHeight = e.NewSize.Height;
            }
        };

        Timeline.ScrubStarted += () => ViewModel?.BeginScrub();
        Timeline.Scrubbed += t => ViewModel?.ScrubTo(t);
        Timeline.ScrubEnded += () => ViewModel?.EndScrub();
        Timeline.ContextMenuRequested += OnTimelineContextMenuRequested;

        PreviewOverlay.TransformDragStarted = () => ViewModel?.BeginClipTransformDrag();
        PreviewOverlay.TransformPreviewed = (clipId, scale, offX, offY, rotDeg) =>
            ViewModel?.PreviewClipTransformFromOverlay(clipId, scale, offX, offY, rotDeg);
        PreviewOverlay.TransformDragCommitted = () => ViewModel?.CommitClipTransformDrag();
        PreviewOverlay.TransformDragCancelled = () => ViewModel?.CancelUiTransactionIfActive();

        TrackHeadersScroller.AddHandler(InputElement.PointerWheelChangedEvent, (_, e) =>
        {
            if (ViewModel is null) return;
            ViewModel.TimelineVerticalOffset = Math.Clamp(
                ViewModel.TimelineVerticalOffset - e.Delta.Y * 28.0,
                0.0,
                ViewModel.MaxTimelineVerticalOffset);
            e.Handled = true;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        ClipGainSlider.AddHandler(PointerPressedEvent, (_, _) => ViewModel?.BeginClipGainDrag(), RoutingStrategies.Tunnel, handledEventsToo: true);
        ClipGainSlider.AddHandler(PointerReleasedEvent, (_, _) => ViewModel?.CommitClipGainDrag(), RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        ClipGainSlider.AddHandler(PointerCaptureLostEvent, (_, _) => ViewModel?.CommitClipGainDrag(), RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);

        foreach (var transformSlider in new[] { ClipScaleSlider, ClipOffsetXSlider, ClipOffsetYSlider, ClipRotationSlider, ClipOpacitySlider })
        {
            transformSlider.AddHandler(PointerPressedEvent, (_, _) => ViewModel?.BeginClipTransformDrag(), RoutingStrategies.Tunnel, handledEventsToo: true);
            transformSlider.AddHandler(PointerReleasedEvent, (_, _) => ViewModel?.CommitClipTransformDrag(), RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
            transformSlider.AddHandler(PointerCaptureLostEvent, (_, _) => ViewModel?.CommitClipTransformDrag(), RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        }

        MediaBinList.AddHandler(InputElement.PointerPressedEvent, OnMediaBinPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        MediaBinCacheList.AddHandler(InputElement.PointerPressedEvent, OnMediaBinCachePointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(InputElement.PointerMovedEvent, OnMediaBinPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(InputElement.PointerReleasedEvent, (_, _) =>
        {
            _binDragStart = null;
            _binDragItem = null;
            _cacheDragItem = null;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        DataContextChanged += (_, _) =>
        {
            if (ViewModel is not null)
            {
                Timeline.EditHost = ViewModel.TimelineEditHost;
                ViewModel.PreviewFrameInvalidated += () => PreviewImage.InvalidateVisual();
                ViewModel.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(MainWindowViewModel.TimelineVerticalOffset) && ViewModel is not null)
                        TrackHeadersScroller.Offset = new Vector(0, ViewModel.TimelineVerticalOffset);
                };
            }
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
            case Key.Escape:
                if (PreviewOverlay.CancelActiveGesture())
                {
                    e.Handled = true;
                }
                else if (Timeline.CancelActiveGesture())
                {
                    e.Handled = true;
                }
                else if (_resizingTrack is not null)
                {
                    _resizingTrack = null;
                    ViewModel.CancelUiTransactionIfActive();
                    e.Handled = true;
                }
                break;
            case Key.Z when ctrl && shift:
                ViewModel.RedoCommand.Execute(null);
                e.Handled = true;
                break;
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
            case Key.S when !ctrl:
                ViewModel.SplitAtPlayheadCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.K when ctrl:
                ViewModel.SplitAtPlayheadCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Delete:
            case Key.Back:
                if (MediaBinList.IsKeyboardFocusWithin && MediaBinList.SelectedItem is MediaBinItemViewModel binItem)
                    ViewModel.RemoveMediaBinItem(binItem);
                else
                    ViewModel.DeleteSelectedWithShift(shift);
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
                _ = OpenExportDialogAsync();
                e.Handled = true;
                break;
            case Key.C when ctrl:
                ViewModel.CopySelectedClipCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.V when ctrl:
                ViewModel.PasteClipAtPlayheadCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.D when ctrl:
                ViewModel.DuplicateSelectedClipCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.I when !ctrl:
                ViewModel.SetInPointCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.O when !ctrl:
                ViewModel.SetOutPointCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.X when !ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Alt):
                ViewModel.ClearInOutPointsCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.R when !ctrl:
                ViewModel.ToggleRippleCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.M when !ctrl:
                ViewModel.MuteSelectedTrackCommand.Execute(null);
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

    private void OnBinTilesViewClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null) ViewModel.BinView = BinViewMode.Tiles;
    }

    private void OnBinDetailsViewClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null) ViewModel.BinView = BinViewMode.List;
    }

    private void OnBinCacheViewClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not null) ViewModel.BinView = BinViewMode.Cache;
    }

    private void OnRefreshCacheListClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.RefreshCacheUsageAsync();
    }

    private void OnClearUnusedCachesClick(object? sender, RoutedEventArgs e)
    {
        ViewModel?.CleanUnusedCachesCommand.Execute(null);
    }

    private void OnAddCachedItemClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (ViewModel is null) return;
        if ((sender as Control)?.DataContext is CachedBinItemViewModel item)
            ViewModel.AddCachedItemToTimeline(item);
    }

    private void OnClearCachedItemClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (ViewModel is null) return;
        if ((sender as Control)?.DataContext is CachedBinItemViewModel item)
            ViewModel.ClearCacheById(item.CacheId, item.ProjectAssetId, item.OriginalPath);
    }

    private void OnMediaBinCacheDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel is null || IsClickInsideButton(e.Source)) return;
        if (MediaBinCacheList.SelectedItem is CachedBinItemViewModel item)
            ViewModel.AddCachedItemToTimeline(item);
    }

    private void OnMediaBinRemoveItemClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (ViewModel is null) return;
        if ((sender as Control)?.DataContext is MediaBinItemViewModel item)
            ViewModel.RemoveMediaBinItem(item, removeFromTimelineToo: false);
    }

    private static bool IsClickInsideButton(object? source) =>
        source is Visual v && (v is Button || v.FindAncestorOfType<Button>() is not null);

    private void OnMediaBinDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel is null || IsClickInsideButton(e.Source)) return;
        if (MediaBinList.SelectedItem is MediaBinItemViewModel item)
        {
            ViewModel.InsertAssetAtPlayhead(item.AssetId);
        }
    }

    private static MediaBinItemViewModel? ResolveBinItemFromSource(object? source)
    {
        if (source is StyledElement se && se.DataContext is MediaBinItemViewModel direct)
            return direct;
        if (source is Visual v)
        {
            var container = v.FindAncestorOfType<ListBoxItem>();
            if (container?.DataContext is MediaBinItemViewModel containerItem)
                return containerItem;
        }
        return null;
    }

    private static CachedBinItemViewModel? ResolveCacheItemFromSource(object? source)
    {
        if (source is StyledElement se && se.DataContext is CachedBinItemViewModel direct)
            return direct;
        if (source is Visual v)
        {
            var container = v.FindAncestorOfType<ListBoxItem>();
            if (container?.DataContext is CachedBinItemViewModel containerItem)
                return containerItem;
        }
        return null;
    }

    private void OnMediaBinCachePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsClickInsideButton(e.Source)) return;
        var pt = e.GetCurrentPoint(MediaBinCacheList);

        if (pt.Properties.IsRightButtonPressed && ViewModel is not null)
        {
            if (ResolveCacheItemFromSource(e.Source) is { } rItem)
            {
                MediaBinCacheList.SelectedItem = rItem;
                ShowMediaBinCacheContextMenu(rItem);
                e.Handled = true;
            }
            return;
        }

        if (!pt.Properties.IsLeftButtonPressed) return;

        if (ResolveCacheItemFromSource(e.Source) is { } item && item.CanAddToTimeline)
        {
            _binDragStart = pt.Position;
            _binDragItem = null;
            _cacheDragItem = item;
        }
        else
        {
            _binDragStart = null;
            _binDragItem = null;
            _cacheDragItem = null;
        }
    }

    private void ShowMediaBinCacheContextMenu(CachedBinItemViewModel item)
    {
        if (ViewModel is null) return;
        var items = new List<object>();

        var addItem = new MenuItem
        {
            Header = "Add to Timeline at Playhead",
            IsEnabled = item.CanAddToTimeline
        };
        addItem.Click += (_, _) => ViewModel.AddCachedItemToTimeline(item);
        items.Add(addItem);

        items.Add(new Separator());

        var clearItem = new MenuItem
        {
            Header = $"Clear cache ({item.FormattedSize})"
        };
        clearItem.Click += (_, _) => ViewModel.ClearCacheById(item.CacheId, item.ProjectAssetId, item.OriginalPath);
        items.Add(clearItem);

        var menu = new ContextMenu { ItemsSource = items };
        MediaBinCacheList.ContextMenu = menu;
        menu.Open(MediaBinCacheList);
    }

    private void OnMediaBinPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsClickInsideButton(e.Source)) return;
        var pt = e.GetCurrentPoint(MediaBinList);

        if (pt.Properties.IsRightButtonPressed && ViewModel is not null)
        {
            if (ResolveBinItemFromSource(e.Source) is { } rItem)
            {
                MediaBinList.SelectedItem = rItem;
                ShowMediaBinContextMenu(rItem);
                e.Handled = true;
            }
            return;
        }

        if (!pt.Properties.IsLeftButtonPressed) return;

        if (ResolveBinItemFromSource(e.Source) is { } item)
        {
            _binDragStart = pt.Position;
            _binDragItem = item;
            _cacheDragItem = null;
        }
        else
        {
            _binDragStart = null;
            _binDragItem = null;
            _cacheDragItem = null;
        }
    }

    private void ShowMediaBinContextMenu(MediaBinItemViewModel item)
    {
        if (ViewModel is null) return;
        var items = new List<object>();

        var insertItem = new MenuItem
        {
            Header = "Insert at Playhead",
            IsEnabled = item.IsReadyToInsert
        };
        insertItem.Click += (_, _) => ViewModel.InsertAssetAtPlayhead(item.AssetId);
        items.Add(insertItem);

        if (item.Asset.State == NinjaVideo.Core.AssetState.Failed)
        {
            var relinkItem = new MenuItem { Header = "Relink file..." };
            relinkItem.Click += async (_, _) =>
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = $"Relink {item.FileName}",
                    AllowMultiple = false
                });
                string? path = files.FirstOrDefault()?.TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(path))
                    await ViewModel.RelinkAssetAsync(item.AssetId, path);
            };
            items.Add(relinkItem);
        }

        if (item.Asset.Kind == NinjaVideo.Core.MediaKind.Video &&
            item.Asset.State is not NinjaVideo.Core.AssetState.Probing and not NinjaVideo.Core.AssetState.Quarantined and not NinjaVideo.Core.AssetState.Failed)
        {
            if (item.Asset.State == NinjaVideo.Core.AssetState.ReadyWithProxy)
            {
                items.Add(new MenuItem
                {
                    Header = "Video proxy: Ready (active)",
                    IsEnabled = false
                });
            }
            else if (item.IsProxyActive || item.Asset.State == NinjaVideo.Core.AssetState.Transcoding)
            {
                items.Add(new MenuItem
                {
                    Header = $"Transcoding video proxy ({item.Asset.ProxyProgressPercent}%)...",
                    IsEnabled = false
                });
            }
            else
            {
                var transcodeItem = new MenuItem { Header = "Transcode video proxy" };
                transcodeItem.Click += (_, _) => ViewModel.TranscodeMediaBinItem(item);
                items.Add(transcodeItem);
            }
        }

        if (item.Asset.HasAudio &&
            item.Asset.Kind != NinjaVideo.Core.MediaKind.Image &&
            item.Asset.State is not NinjaVideo.Core.AssetState.Probing and not NinjaVideo.Core.AssetState.Quarantined and not NinjaVideo.Core.AssetState.Failed)
        {
            if (item.HasAudioCache)
            {
                items.Add(new MenuItem
                {
                    Header = "Audio cache: Extracted",
                    IsEnabled = false
                });
            }
            else
            {
                var extractAudioItem = new MenuItem { Header = "Extract audio & waveform" };
                extractAudioItem.Click += (_, _) => ViewModel.ExtractAudioMediaBinItem(item);
                items.Add(extractAudioItem);
            }
        }

        if (item.IsCached && !string.IsNullOrEmpty(item.CacheId))
        {
            var clearCacheItem = new MenuItem
            {
                Header = $"Clear cache ({item.CacheSizeText})"
            };
            clearCacheItem.Click += (_, _) => ViewModel.ClearCacheById(item.CacheId, item.AssetId, item.OriginalPath);
            items.Add(clearCacheItem);
        }

        items.Add(new Separator());

        if (item.TimelineUseCount > 0)
        {
            var removeBinOnly = new MenuItem
            {
                Header = $"Remove from Bin (in use by {item.TimelineUseCount} clip(s))",
                IsEnabled = false
            };
            items.Add(removeBinOnly);

            var removeAll = new MenuItem
            {
                Header = $"Remove from Bin & Timeline ({item.TimelineUseCount} clip(s))"
            };
            removeAll.Click += (_, _) => ViewModel.RemoveMediaBinItem(item, removeFromTimelineToo: true);
            items.Add(removeAll);
        }
        else
        {
            var removeItem = new MenuItem { Header = "Remove from Bin (Del)" };
            removeItem.Click += (_, _) => ViewModel.RemoveMediaBinItem(item, removeFromTimelineToo: false);
            items.Add(removeItem);
        }

        var menu = new ContextMenu { ItemsSource = items };
        MediaBinList.ContextMenu = menu;
        menu.Open(MediaBinList);
    }

    private async void OnMediaBinPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_binDragStart is null || (_binDragItem is null && _cacheDragItem is null)) return;
        Visual referenceList = _cacheDragItem is not null ? MediaBinCacheList : MediaBinList;
        var pt = e.GetCurrentPoint(referenceList);
        if (!pt.Properties.IsLeftButtonPressed)
        {
            _binDragStart = null;
            _binDragItem = null;
            _cacheDragItem = null;
            return;
        }

        var delta = pt.Position - _binDragStart.Value;
        if (Math.Abs(delta.X) < 6 && Math.Abs(delta.Y) < 6) return;

        var binItem = _binDragItem;
        var cacheItem = _cacheDragItem;
        _binDragStart = null;
        _binDragItem = null;
        _cacheDragItem = null;

        var data = new DataObject();
        if (binItem is not null)
        {
            data.Set("NinjaVideo.AssetId", binItem.AssetId.ToString("D"));
        }
        else if (cacheItem is not null)
        {
            if (cacheItem.ProjectAssetId is { } projAssetId)
            {
                data.Set("NinjaVideo.AssetId", projAssetId.ToString("D"));
            }
            else if (!string.IsNullOrWhiteSpace(cacheItem.OriginalPath))
            {
                data.Set("NinjaVideo.CachedPath", cacheItem.OriginalPath);
                data.Set("NinjaVideo.CachedName", cacheItem.DisplayName);
                data.Set("NinjaVideo.CachedKind", cacheItem.InferredKind.ToString());
            }
            else
            {
                return;
            }
        }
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

    private void OnExportClick(object? sender, RoutedEventArgs e) => _ = OpenExportDialogAsync();

    private void OnSnapFrameClick(object? sender, RoutedEventArgs e) => _ = SnapFrameAsync();

    private async Task SnapFrameAsync()
    {
        if (ViewModel is null) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save Frame Snapshot (PNG)",
            SuggestedFileName = ViewModel.BuildDefaultSnapshotFileName(),
            DefaultExtension = "png",
            FileTypeChoices = [new FilePickerFileType("PNG Image") { Patterns = ["*.png"] }]
        });

        string? path = file?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
            await ViewModel.SaveFrameSnapshotAsync(path);
    }

    private async Task OpenExportDialogAsync()
    {
        if (ViewModel is null) return;
        var presets = await ViewModel.GetAvailableExportPresetsAsync();
        var dlg = new ExportDialog(ViewModel.Document, ViewModel.CurrentProjectPath, presets, ViewModel.InPoint, ViewModel.OutPoint);
        bool confirmed = await dlg.ShowDialog<bool>(this);
        if (confirmed && dlg.ChosenPreset is not null && !string.IsNullOrWhiteSpace(dlg.ChosenDestinationPath))
        {
            ViewModel.StartExport(dlg.ChosenPreset, dlg.ChosenDestinationPath, dlg.ChosenRangeStart, dlg.ChosenRangeEnd);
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

    private void OnTransitionChipPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control ctrl) return;
        var pt = e.GetCurrentPoint(ctrl);
        if (pt.Properties.IsLeftButtonPressed)
            _transitionDragStart = pt.Position;
    }

    private async void OnTransitionChipPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_transitionDragStart is null || sender is not Control ctrl) return;
        var pt = e.GetCurrentPoint(ctrl);
        if (!pt.Properties.IsLeftButtonPressed)
        {
            _transitionDragStart = null;
            return;
        }

        var delta = pt.Position - _transitionDragStart.Value;
        if (Math.Abs(delta.X) < 4 && Math.Abs(delta.Y) < 4) return;

        _transitionDragStart = null;
        var data = new DataObject();
        data.Set("NinjaVideo.Transition", NinjaVideo.Core.TransitionType.CrossFade.ToString());
        await DragDrop.DoDragDrop(e, data, DragDropEffects.Copy);
    }

    private void OnTimelineContextMenuRequested(
        Guid? clipId,
        Guid? transitionId,
        Guid? cutLeftId,
        Guid? cutRightId,
        Guid trackId,
        NinjaVideo.Core.TimeCode clickTime,
        PointerPressedEventArgs e)
    {
        if (ViewModel is null) return;
        var items = new List<object>();

        if (transitionId is { } tid)
        {
            var existing = ViewModel.Document.Transitions.FirstOrDefault(t => t.Id == tid);
            if (existing is not null)
            {
                bool isAudio = ViewModel.GetTrackKind(existing.TrackId) == NinjaVideo.Core.TrackKind.Audio;
                var typeMenu = new MenuItem { Header = "Transition type ▸" };
                var types = isAudio
                    ? new[] { NinjaVideo.Core.TransitionType.CrossFade }
                    : Enum.GetValues<NinjaVideo.Core.TransitionType>();
                typeMenu.ItemsSource = types.Select(tp =>
                {
                    var mi = new MenuItem { Header = tp.ToString() };
                    mi.Click += (_, _) => ViewModel.TryAddOrSwitchTransitionOnCut(existing.LeftClipId, existing.RightClipId, tp);
                    return mi;
                }).ToList();
                items.Add(typeMenu);
            }

            var removeItem = new MenuItem { Header = "Remove transition (Del)" };
            removeItem.Click += (_, _) => ViewModel.RemoveTransitionById(tid);
            items.Add(removeItem);

            items.Add(new Separator());

            var propsItem = new MenuItem { Header = "Properties" };
            propsItem.Click += (_, _) => ViewModel.SelectTransitionForProperties(tid);
            items.Add(propsItem);
        }
        else if (clipId is { } cid)
        {
            var splitItem = new MenuItem
            {
                Header = "Split at playhead (S)",
                IsEnabled = ViewModel.CanSplitClip(cid)
            };
            splitItem.Click += (_, _) => ViewModel.SplitClipById(cid);
            items.Add(splitItem);

            var detachItem = new MenuItem
            {
                Header = "Detach audio",
                IsEnabled = ViewModel.CanDetachAudio(cid)
            };
            detachItem.Click += (_, _) => ViewModel.DetachAudioForClip(cid);
            items.Add(detachItem);

            var normItem = new MenuItem
            {
                Header = "Normalize audio (-1 dBFS)",
                IsEnabled = ViewModel.CanNormalizeClipAudio(cid)
            };
            normItem.Click += (_, _) => ViewModel.NormalizeClipAudio(cid);
            items.Add(normItem);

            items.Add(new Separator());

            var copyItem = new MenuItem { Header = "Copy (Ctrl+C)" };
            copyItem.Click += (_, _) => { ViewModel.SelectClipForProperties(cid); ViewModel.CopySelectedClipCommand.Execute(null); };
            items.Add(copyItem);

            var dupItem = new MenuItem { Header = "Duplicate (Ctrl+D)" };
            dupItem.Click += (_, _) => ViewModel.DuplicateClipById(cid);
            items.Add(dupItem);

            double[] fadePresets = [0.0, 0.25, 0.5, 1.0, 2.0, 3.0];
            var fadeInMenu = new MenuItem { Header = "Fade in ▸" };
            fadeInMenu.ItemsSource = fadePresets.Select(sec =>
            {
                var mi = new MenuItem { Header = sec == 0.0 ? "Off (0 s)" : $"{sec:0.##} s" };
                mi.Click += (_, _) => ViewModel.SetClipFadeInSeconds(cid, sec);
                return mi;
            }).ToList();
            items.Add(fadeInMenu);

            var fadeOutMenu = new MenuItem { Header = "Fade out ▸" };
            fadeOutMenu.ItemsSource = fadePresets.Select(sec =>
            {
                var mi = new MenuItem { Header = sec == 0.0 ? "Off (0 s)" : $"{sec:0.##} s" };
                mi.Click += (_, _) => ViewModel.SetClipFadeOutSeconds(cid, sec);
                return mi;
            }).ToList();
            items.Add(fadeOutMenu);

            items.Add(new Separator());

            var deleteItem = new MenuItem { Header = "Delete (Del)" };
            deleteItem.Click += (_, _) => ViewModel.DeleteClipById(cid, ripple: false);
            items.Add(deleteItem);

            var rippleDeleteItem = new MenuItem { Header = "Ripple delete" };
            rippleDeleteItem.Click += (_, _) => ViewModel.DeleteClipById(cid, ripple: true);
            items.Add(rippleDeleteItem);

            (Guid Left, Guid Right)? pair = (cutLeftId is { } cl && cutRightId is { } cr)
                ? (cl, cr)
                : (ViewModel.FindAdjacentPairForClip(cid) is { } adj ? (adj.Left.Id, adj.Right.Id) : null);

            if (pair is { } p)
            {
                bool isAudio = ViewModel.GetTrackKind(trackId) == NinjaVideo.Core.TrackKind.Audio;
                var trMenu = new MenuItem { Header = "Transition ▸" };
                var types = isAudio
                    ? new[] { NinjaVideo.Core.TransitionType.CrossFade }
                    : Enum.GetValues<NinjaVideo.Core.TransitionType>();
                trMenu.ItemsSource = types.Select(tp =>
                {
                    var mi = new MenuItem { Header = tp.ToString() };
                    mi.Click += (_, _) => ViewModel.TryAddOrSwitchTransitionOnCut(p.Item1, p.Item2, tp);
                    return mi;
                }).ToList();
                items.Add(trMenu);
            }

            if (ViewModel.GetTrackKind(trackId) == NinjaVideo.Core.TrackKind.Video)
            {
                var clickedClip = ViewModel.Document.Clips.FirstOrDefault(c => c.Id == cid);
                if (clickedClip is not null)
                {
                    var fillToggle = new MenuItem
                    {
                        Header = clickedClip.FillFrame ? "Fit inside frame (letterbox)" : "Fill / Crop to frame"
                    };
                    fillToggle.Click += (_, _) => ViewModel.ToggleClipFillFrame(cid);
                    items.Add(fillToggle);

                    var resetTransform = new MenuItem { Header = "Reset transform" };
                    resetTransform.Click += (_, _) => ViewModel.ResetClipTransform(cid);
                    items.Add(resetTransform);
                }
            }

            items.Add(new Separator());

            var propsItem = new MenuItem { Header = "Properties" };
            propsItem.Click += (_, _) => ViewModel.SelectClipForProperties(cid);
            items.Add(propsItem);
        }
        else
        {
            if (ViewModel.CanCloseGapAt(trackId, clickTime))
            {
                var closeGapItem = new MenuItem { Header = "Close empty gap" };
                closeGapItem.Click += (_, _) => ViewModel.CloseGapAt(trackId, clickTime);
                items.Add(closeGapItem);
            }

            if (ViewModel.HasCopiedClip)
            {
                var pasteItem = new MenuItem { Header = "Paste clip here (Ctrl+V)" };
                pasteItem.Click += (_, _) => ViewModel.PasteClipAtTime(clickTime, trackId);
                items.Add(pasteItem);
            }

            if (items.Count > 0)
                items.Add(new Separator());

            var setInItem = new MenuItem { Header = "Set In point (I)" };
            setInItem.Click += (_, _) => { ViewModel.Playhead = clickTime; ViewModel.SetInPointCommand.Execute(null); };
            items.Add(setInItem);

            var setOutItem = new MenuItem { Header = "Set Out point (O)" };
            setOutItem.Click += (_, _) => { ViewModel.Playhead = clickTime; ViewModel.SetOutPointCommand.Execute(null); };
            items.Add(setOutItem);

            if (ViewModel.HasInOutRange)
            {
                var clearIoItem = new MenuItem { Header = "Clear In/Out points" };
                clearIoItem.Click += (_, _) => ViewModel.ClearInOutPointsCommand.Execute(null);
                items.Add(clearIoItem);
            }

            items.Add(new Separator());

            var addVideoItem = new MenuItem { Header = "Add video track" };
            addVideoItem.Click += (_, _) => ViewModel.AddVideoTrackCommand.Execute(null);
            items.Add(addVideoItem);

            var addAudioItem = new MenuItem { Header = "Add audio track" };
            addAudioItem.Click += (_, _) => ViewModel.AddAudioTrackCommand.Execute(null);
            items.Add(addAudioItem);

            items.Add(new Separator());

            var zoomFitItem = new MenuItem { Header = "Zoom to fit (F)" };
            zoomFitItem.Click += (_, _) => ViewModel.ZoomFitCommand.Execute(null);
            items.Add(zoomFitItem);
        }

        var menu = new ContextMenu { ItemsSource = items };
        Timeline.ContextMenu = menu;
        menu.Open(Timeline);
    }

    private void OnTrackResizePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ViewModel is null || sender is not Control ctrl) return;
        if (!e.GetCurrentPoint(ctrl).Properties.IsLeftButtonPressed) return;
        if (ctrl.DataContext is not TrackHeaderViewModel header) return;

        _resizingTrack = header;
        _trackResizeStartScreenY = e.GetPosition(this).Y;
        _trackResizeStartHeight = header.HeightPx;
        ViewModel.BeginTrackResize(header.TrackId);
        e.Pointer.Capture(ctrl);
        e.Handled = true;
    }

    private void OnTrackResizePointerMoved(object? sender, PointerEventArgs e)
    {
        if (ViewModel is null || _resizingTrack is null) return;
        int deltaY = (int)Math.Round(e.GetPosition(this).Y - _trackResizeStartScreenY);
        ViewModel.PreviewTrackHeight(_resizingTrack.TrackId, _trackResizeStartHeight + deltaY);
        e.Handled = true;
    }

    private void OnTrackResizePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_resizingTrack is null) return;
        _resizingTrack = null;
        e.Pointer.Capture(null);
        ViewModel?.CommitTrackResize();
        e.Handled = true;
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_forceClose && !Program.SmokeStartupMode && ViewModel is { IsDirty: true })
        {
            e.Cancel = true;
            ViewModel.HasUnsavedClosePrompt = true;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel?.DisposeExportQueue();
        ViewModel?.TimelineMediaCache.Dispose();
        base.OnClosed(e);
    }

    private async void OnSaveAndCloseClick(object? sender, RoutedEventArgs e)
    {
        await SaveAsync();
        if (ViewModel is { IsDirty: false })
        {
            _forceClose = true;
            Close();
        }
    }

    private void OnDiscardAndCloseClick(object? sender, RoutedEventArgs e)
    {
        _forceClose = true;
        if (ViewModel is not null)
            ViewModel.HasUnsavedClosePrompt = false;
        Close();
    }
}
