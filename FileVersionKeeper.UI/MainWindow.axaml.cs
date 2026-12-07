using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using FileVersionKeeper.Core;

namespace FileVersionKeeper.UI;

public sealed partial class MainWindow : Window
{
    private readonly UiSettingsStore _settings = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileVersionKeeper", "ui-settings.json"));
    private readonly SessionLogger _logger = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FileVersionKeeper", "logs"));
    private CancellationTokenSource? _operation;
    private readonly List<string> _results = [];
    private int _completed;

    public MainWindow()
    {
        AvaloniaXamlLoader.Load(this);
        C<Button>("RootPicker").Click += async (_, _) => await PickFolderAsync(true);
        C<Button>("FolderPicker").Click += async (_, _) => await PickFolderAsync(false);
        C<Button>("FilePicker").Click += async (_, _) => await PickFileAsync();
        C<Button>("SaveButton").Click += (_, _) => SaveSettings();
        C<Button>("SyncButton").Click += async (_, _) => await SyncAsync();
        C<Button>("ProcessButton").Click += async (_, _) => await ProcessAsync();
        C<Button>("CancelButton").Click += (_, _) => { _operation?.Cancel(); SetStatus("Cancelling…"); };
        C<ComboBox>("ProcessorCombo").SelectionChanged += (_, _) => UpdateProcessorInfo();
        Closing += (_, e) =>
        {
            if (_operation is not null) { e.Cancel = true; _operation.Cancel(); SetStatus("Cancelling; close again when finished."); }
            else _logger.Dispose();
        };
        try { ApplySettings(_settings.Load()); }
        catch (Exception ex) { _logger.Write($"Settings load failed ({ex.GetType().Name})."); SetStatus($"Could not load settings: {ex.Message}. Existing settings were not overwritten."); }
        UpdateProcessorInfo();
    }

    private T C<T>(string name) where T : Control => this.FindControl<T>(name)!;
    private string Text(string name) => C<TextBox>(name).Text?.Trim() ?? "";
    private int Index(string name) => C<ComboBox>(name).SelectedIndex;
    private bool Checked(string name) => C<CheckBox>(name).IsChecked == true;

    private UiSettings ReadSettings() => new()
    {
        Root = Text("RootFolderText"), Scope = Text("ScopeText"), Processor = Index("ProcessorCombo"),
        Container = Index("ContainerCombo"), Codec = Index("CodecCombo"), Resolution = Index("ResolutionCombo"),
        Verifier = Index("VerifierCombo"), JsonFormat = Index("JsonFormatCombo"), Hardware = Checked("HardwareCheck"),
        Quality = Text("QualityText"), Reduction = Text("ReductionText"), Match = Text("MatchText"),
        Percentage = Text("PercentageText"),
        HandBrake = Text("HandBrakeText"), Ffmpeg = Text("FfmpegText"), Ffprobe = Text("FfprobeText"),
        OllamaEndpoint = Text("OllamaEndpointText"), OllamaModel = Text("OllamaModelText"), Checksums = Text("ChecksumText")
    };

    private void ApplySettings(UiSettings s)
    {
        C<TextBox>("RootFolderText").Text = s.Root; C<TextBox>("ScopeText").Text = s.Scope;
        C<ComboBox>("ProcessorCombo").SelectedIndex = s.Processor; C<ComboBox>("ContainerCombo").SelectedIndex = s.Container;
        C<ComboBox>("CodecCombo").SelectedIndex = s.Codec; C<ComboBox>("ResolutionCombo").SelectedIndex = s.Resolution;
        C<ComboBox>("VerifierCombo").SelectedIndex = s.Verifier; C<ComboBox>("JsonFormatCombo").SelectedIndex = s.JsonFormat;
        C<CheckBox>("HardwareCheck").IsChecked = s.Hardware; C<CheckBox>("DeleteCheck").IsChecked = false;
        C<TextBox>("QualityText").Text = s.Quality; C<TextBox>("ReductionText").Text = s.Reduction;
        C<TextBox>("PercentageText").Text = s.Percentage;
        C<TextBox>("MatchText").Text = s.Match; C<TextBox>("HandBrakeText").Text = s.HandBrake;
        C<TextBox>("FfmpegText").Text = s.Ffmpeg; C<TextBox>("FfprobeText").Text = s.Ffprobe;
        C<TextBox>("OllamaEndpointText").Text = s.OllamaEndpoint; C<TextBox>("OllamaModelText").Text = s.OllamaModel;
        C<TextBox>("ChecksumText").Text = s.Checksums;
    }

    private void UpdateProcessorInfo() => C<TextBlock>("ProcessorInfo").Text = Index("ProcessorCombo") == 0
        ? "HandBrakeCLI: x264/x265 or Intel QSV; quality uses HandBrake's --quality."
        : "FFmpeg: libx264/libx265 or Intel QSV; quality uses CRF or QSV global quality (whole numbers 1–51).";

    private void SaveSettings()
    {
        try { _settings.Save(ReadSettings()); _logger.Write("Settings saved."); SetStatus("Settings saved."); }
        catch (Exception ex) { _logger.Write($"Settings save failed ({ex.GetType().Name})."); SetStatus($"Could not save settings: {ex.Message}"); }
    }

    private async Task PickFolderAsync(bool root)
    {
        try
        {
            var selection = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = root ? "Select root folder" : "Select batch folder", AllowMultiple = false });
            var path = selection.FirstOrDefault()?.TryGetLocalPath();
            if (path is null) return;
            if (!root) Workflow.ValidateScope(Text("RootFolderText"), path);
            C<TextBox>(root ? "RootFolderText" : "ScopeText").Text = path;
            if (root) C<TextBox>("ScopeText").Text = "";
        }
        catch (Exception ex) { SetStatus(ex.Message); }
    }

    private async Task PickFileAsync()
    {
        try
        {
            var selection = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Select video file", AllowMultiple = false });
            var path = selection.FirstOrDefault()?.TryGetLocalPath();
            if (path is null) return;
            Workflow.ValidateScope(Text("RootFolderText"), path);
            C<TextBox>("ScopeText").Text = path;
        }
        catch (Exception ex) { SetStatus(ex.Message); }
    }

    private void BeginOperation()
    {
        _operation = new CancellationTokenSource();
        _results.Clear(); RefreshResults(); _completed = 0;
        C<TabControl>("Options").IsEnabled = false;
        C<Button>("SyncButton").IsEnabled = C<Button>("ProcessButton").IsEnabled = false;
        C<Button>("CancelButton").IsEnabled = true;
        C<ProgressBar>("Progress").IsIndeterminate = true;
    }

    private void EndOperation()
    {
        _operation?.Dispose(); _operation = null;
        C<TabControl>("Options").IsEnabled = true;
        C<Button>("SyncButton").IsEnabled = C<Button>("ProcessButton").IsEnabled = true;
        C<Button>("CancelButton").IsEnabled = false;
        C<ProgressBar>("Progress").IsIndeterminate = false;
    }

    private async Task SyncAsync()
    {
        var settings = ReadSettings();
        BeginOperation();
        try
        {
            SetStatus("Synchronizing root…");
            var result = await Workflow.SyncAsync(settings, _operation!.Token, _logger);
            foreach (var item in result.Added) AddResult($"Added: {item}");
            foreach (var item in result.Moved) AddResult($"Moved: {item}");
            foreach (var item in result.Missing) AddResult($"Missing: {item}");
            foreach (var item in result.Incomplete) AddResult($"Incomplete checksum: {item}");
            foreach (var item in result.Conflicts) AddResult($"Conflict: {item}");
            SetStatus($"Sync complete: {result.Added.Count} added, {result.Moved.Count} moved, {result.Missing.Count} missing, {result.Incomplete.Count} incomplete, {result.Conflicts.Count} conflicts.");
        }
        catch (OperationCanceledException) { SetStatus("Sync cancelled."); }
        catch (Exception ex) { SetStatus($"Sync failed: {ex.Message}"); }
        finally { EndOperation(); }
    }

    private async Task ProcessAsync()
    {
        var settings = ReadSettings();
        var autoDelete = Checked("DeleteCheck");
        C<CheckBox>("DeleteCheck").IsChecked = false;
        BeginOperation();
        try
        {
            var request = Workflow.CreateRequest(settings, autoDelete, false);
            if (settings.Resolution != 0)
            {
                SetStatus("Probing videos for resolution changes…");
                var preview = await Task.Run(() => Workflow.PreviewAsync(settings.Root, settings.Scope, request.Resolution!, new FfprobeMediaProbe(settings.Ffprobe), _operation!.Token));
                if (preview.Count == 0) { SetStatus("No supported videos found."); return; }
                var upscales = preview.Any(p => p.Target.Change == ResolutionChange.Upscale);
                var lines = preview.Select(p => $"{p.Path}: {p.Source.Width}×{p.Source.Height} → {p.Target.Width}×{p.Target.Height} ({p.Target.Change})");
                var message = string.Join(Environment.NewLine, lines);
                if (upscales) message += "\n\nWARNING: This batch includes upscaling. Continue only to explicitly allow upscaling for this batch.";
                message += "\n\nDo not change the input tree during processing.";
                if (!await ConfirmAsync(message, upscales ? "Allow upscaling and process" : "Process")) { SetStatus("Processing cancelled before starting."); return; }
                _operation!.Token.ThrowIfCancellationRequested();
                request = request with { AllowUpscaling = upscales };
            }
            SetStatus("Processing… completed files: 0");
            var progress = new Progress<FileProcessingOutcome>(outcome =>
            {
                _completed++;
                AddResult($"{(outcome.Success ? "OK" : "FAILED")}: {outcome.InputPath} — {outcome.Message} (original {(outcome.OriginalDeleted ? "deleted" : "retained")})");
                SetStatus($"Processing… completed files: {_completed}");
            });
            var outcomes = await Workflow.RunAsync(settings, request, progress, _operation!.Token, logger: _logger);
            SetStatus($"Finished: {outcomes.Count} files/results; {outcomes.Count(o => !o.Success)} failed.");
        }
        catch (OperationCanceledException) { _logger.Write("Processing operation cancelled."); SetStatus("Processing cancelled; completed results remain above."); }
        catch (Exception ex) { _logger.Write($"Processing operation failed ({ex.GetType().Name})."); SetStatus($"Processing failed: {ex.Message}"); }
        finally { EndOperation(); }
    }

    private async Task<bool> ConfirmAsync(string message, string action)
    {
        var dialog = new Window { Title = "Resolution preview", Width = 760, Height = 480, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var content = new TextBox { Text = message, IsReadOnly = true, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var confirm = new Button { Content = action };
        var cancel = new Button { Content = "Cancel" };
        confirm.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { confirm, cancel } };
        var grid = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Avalonia.Thickness(12), RowSpacing = 8 };
        Grid.SetRow(buttons, 1); grid.Children.Add(content); grid.Children.Add(buttons); dialog.Content = grid;
        return await dialog.ShowDialog<bool>(this);
    }

    private void AddResult(string message) { _results.Add(message); RefreshResults(); }
    private void RefreshResults() => C<ListBox>("Results").ItemsSource = _results.ToArray();
    private void SetStatus(string status) { C<TextBlock>("StatusText").Text = status; }
}
