using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using NinjaVideo.App.ViewModels;
using NinjaVideo.Core;

namespace NinjaVideo.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        AddHandler(DragDrop.DropEvent, OnFileDrop);
        DragDrop.SetAllowDrop(this, true);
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
                ViewModel.ImportPlaceholderCommand.Execute(null);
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
        var files = e.Data.GetFiles();
        if (files is null) return;

        foreach (var item in files)
        {
            var path = item.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) continue;

            if (path.EndsWith(".nvp", StringComparison.OrdinalIgnoreCase))
            {
                ViewModel.OpenFromPath(path);
                return;
            }
        }

        ViewModel.ImportPlaceholderCommand.Execute(null);
    }
}
