using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using NinjaVideo.Compositing;
using NinjaVideo.Core;

namespace NinjaVideo.App;

public partial class ExportDialog : Window
{
    private readonly TimelineDocument _document;
    private readonly string? _projectPath;
    private readonly IReadOnlyList<ExportPreset> _presets;
    private readonly TimeCode? _inPoint;
    private readonly TimeCode? _outPoint;
    private bool _userEditedDestination;
    private bool _suppressTextChanged;

    public ExportPreset? ChosenPreset { get; private set; }
    public string ChosenDestinationPath { get; private set; } = string.Empty;
    public TimeCode? ChosenRangeStart { get; private set; }
    public TimeCode? ChosenRangeEnd { get; private set; }

    public ExportDialog(
        TimelineDocument document,
        string? projectPath,
        IReadOnlyList<ExportPreset> presets,
        TimeCode? inPoint = null,
        TimeCode? outPoint = null)
    {
        InitializeComponent();
        _document = document;
        _projectPath = projectPath;
        _presets = presets;
        _inPoint = inPoint;
        _outPoint = outPoint;

        PresetComboBox.ItemsSource = presets.Select(p => p.PickerLabel).ToList();
        PresetComboBox.SelectedIndex = 0;

        if (_inPoint.HasValue || _outPoint.HasValue)
        {
            var r0 = TimeCode.Clamp(_inPoint ?? TimeCode.Zero, TimeCode.Zero, document.TotalDuration);
            var r1 = TimeCode.Clamp(_outPoint ?? document.TotalDuration, r0, document.TotalDuration);
            if (r1 > r0)
            {
                RangeOnlyCheckBox.IsVisible = true;
                RangeOnlyCheckBox.IsChecked = true;
                var fps = document.Settings.Fps;
                RangeOnlyCheckBox.Content = $"Export In/Out range only ({r0.ToTimecodeString(fps)} → {r1.ToTimecodeString(fps)})";
            }
        }

        var hdrAssets = ColorimetryHelper.FindHdrAssets(document);
        if (hdrAssets.Count > 0)
        {
            HdrWarningBanner.IsVisible = true;
            HdrWarningText.Text = $"HDR / BT.2020 media detected ({hdrAssets.Count} clip(s)): v1 converts HDR/BT.2020 sources to SDR BT.709.";
        }

        UpdateDestinationForPreset(presets[0]);
        ValidateState();
    }

    public ExportDialog() : this(TimelineDocument.CreateDefault(), null, ExportPresets.BaseSoftwarePresets)
    {
    }

    private ExportPreset CurrentPreset =>
        PresetComboBox.SelectedIndex >= 0 && PresetComboBox.SelectedIndex < _presets.Count
            ? _presets[PresetComboBox.SelectedIndex]
            : _presets[0];

    private void OnPresetSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (PresetComboBox.SelectedIndex < 0 || PresetComboBox.SelectedIndex >= _presets.Count) return;
        if (!_userEditedDestination)
            UpdateDestinationForPreset(CurrentPreset);
        ValidateState();
    }

    private void OnDestinationTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_suppressTextChanged) return;
        _userEditedDestination = true;
        ValidateState();
    }

    private void OnOverwriteCheckedChanged(object? sender, RoutedEventArgs e) => ValidateState();

    private void OnRangeCheckedChanged(object? sender, RoutedEventArgs e) => ValidateState();

    private void UpdateDestinationForPreset(ExportPreset preset)
    {
        _suppressTextChanged = true;
        try
        {
            DestinationTextBox.Text = ExportFfmpegBuilder.BuildDefaultOutputPath(_projectPath, preset);
        }
        finally
        {
            _suppressTextChanged = false;
        }
    }

    private async void OnBrowseClick(object? sender, RoutedEventArgs e)
    {
        string current = DestinationTextBox.Text ?? string.Empty;
        string suggested = Path.GetFileName(current);
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Choose Export Destination",
            SuggestedFileName = string.IsNullOrWhiteSpace(suggested) ? "export.mp4" : suggested,
            DefaultExtension = "mp4",
            FileTypeChoices =
            [
                new FilePickerFileType("MP4 Video") { Patterns = ["*.mp4"] }
            ]
        });

        if (file is null) return;
        _suppressTextChanged = true;
        try
        {
            DestinationTextBox.Text = file.Path.LocalPath;
            _userEditedDestination = true;
        }
        finally
        {
            _suppressTextChanged = false;
        }
        ValidateState();
    }

    private (TimeCode? Start, TimeCode? End, TimeCode EffectiveDuration) GetEffectiveRange()
    {
        if (RangeOnlyCheckBox.IsVisible && RangeOnlyCheckBox.IsChecked == true)
        {
            var r0 = TimeCode.Clamp(_inPoint ?? TimeCode.Zero, TimeCode.Zero, _document.TotalDuration);
            var r1 = TimeCode.Clamp(_outPoint ?? _document.TotalDuration, r0, _document.TotalDuration);
            if (r1 > r0)
                return (r0, r1, r1 - r0);
        }
        return (null, null, _document.TotalDuration);
    }

    private void ValidateState()
    {
        var preset = CurrentPreset;
        var (_, _, effDur) = GetEffectiveRange();
        long estBytes = ExportFfmpegBuilder.EstimateRequiredBytes(_document, preset, effDur.Seconds);
        double durSec = effDur.Seconds;
        long totalFrames = Math.Max(1L, effDur.TotalFrames(preset.Fps));
        EstimateTextBlock.Text = $"Duration: {durSec:F1}s ({totalFrames} frames) · Estimated space needed: ~{estBytes / (1024.0 * 1024.0):F0} MB";

        string dest = (DestinationTextBox.Text ?? string.Empty).Trim();
        if (_document.Clips.IsDefaultOrEmpty)
        {
            ValidationBanner.IsVisible = true;
            ValidationText.Text = "Timeline has no clips to export.";
            OverwriteBanner.IsVisible = false;
            StartExportButton.IsEnabled = false;
            return;
        }

        var (ok, err) = ExportFfmpegBuilder.ValidateDestinationAndSpace(dest, estBytes);
        if (!ok)
        {
            ValidationBanner.IsVisible = true;
            ValidationText.Text = err ?? "Invalid export destination.";
            OverwriteBanner.IsVisible = false;
            StartExportButton.IsEnabled = false;
            return;
        }

        ValidationBanner.IsVisible = false;
        bool exists = File.Exists(dest);
        OverwriteBanner.IsVisible = exists;
        StartExportButton.IsEnabled = !exists || (OverwriteCheckBox.IsChecked == true);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);

    private void OnStartExportClick(object? sender, RoutedEventArgs e)
    {
        ValidateState();
        if (!StartExportButton.IsEnabled) return;

        ChosenPreset = CurrentPreset;
        ChosenDestinationPath = (DestinationTextBox.Text ?? string.Empty).Trim();
        var (rStart, rEnd, _) = GetEffectiveRange();
        ChosenRangeStart = rStart;
        ChosenRangeEnd = rEnd;
        Close(true);
    }
}
