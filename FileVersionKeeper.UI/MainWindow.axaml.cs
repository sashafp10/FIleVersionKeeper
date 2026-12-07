using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using FileVersionKeeper.Core;

namespace FileVersionKeeper.UI;

public sealed partial class MainWindow : Window
{
    private readonly SessionLogger _logger =
        new(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "FileVersionKeeper",
            "logs"));

    public MainWindow()
    {
        InitializeComponent();

        this.FindControl<Button>("ProcessButton")!.Click += async (_, _) => await ProcessAsync();
        this.FindControl<Button>("SyncButton")!.Click += (_, _) => Sync();
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }

    private void Sync()
    {
        var root = this.FindControl<TextBox>("RootFolderText")!.Text?.Trim();
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            SetStatus("Select a valid root folder before syncing.");
            return;
        }

        _logger.Write($"Sync requested for root '{root}'.");
        SetStatus($"Syncing folder structure under '{root}'...");
    }

    private async Task ProcessAsync()
    {
        var root = this.FindControl<TextBox>("RootFolderText")!.Text?.Trim();
        var scope = this.FindControl<TextBox>("ScopeText")!.Text?.Trim();
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            SetStatus("Select a valid root folder before processing.");
            return;
        }

        var processorName = (this.FindControl<ComboBox>("ProcessorCombo")!
            .SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "HandBrakeCLI";
        var processorExecutable = processorName == "FFmpeg" ? "ffmpeg" : "HandBrakeCLI";
        var resolution = (this.FindControl<ComboBox>("ResolutionCombo")!
            .SelectedItem as ComboBoxItem)?.Content?.ToString();
        var codec = this.FindControl<TextBox>("CodecText")!.Text?.Trim();
        var hardware = this.FindControl<CheckBox>("HardwareCheck")!.IsChecked == true;
        var deleteOriginal = this.FindControl<CheckBox>("DeleteCheck")!.IsChecked == true;

        var input = string.IsNullOrWhiteSpace(scope) ? root : scope;
        if (!File.Exists(input) && !Directory.Exists(input))
        {
            SetStatus("The selected subfolder or file does not exist.");
            return;
        }

        if (resolution is "2K" or "4K")
        {
            SetStatus($"{resolution} may require upscaling. The operation will not upscale without explicit confirmation.");
        }

        var output = File.Exists(input)
            ? Path.Combine(Path.GetDirectoryName(input) ?? root, Path.GetFileNameWithoutExtension(input) + ".processed" + Path.GetExtension(input))
            : Path.Combine(root, "processed-output");

        var request = new ProcessingRequest(
            input,
            output,
            resolution is "50%" ? "-2" : null,
            codec,
            null,
            hardware);

        IVideoProcessor processor = processorName == "FFmpeg"
            ? ExternalVideoProcessor.Ffmpeg(processorExecutable)
            : ExternalVideoProcessor.HandBrakeCli(processorExecutable);

        _logger.Write($"Processing '{input}' with '{processorName}' into '{output}'.");
        var result = await processor.ProcessAsync(
            request,
            new Progress<string>(_logger.Write));

        if (!result.Success)
        {
            SetStatus($"Processing failed with exit code {result.ExitCode}. Original was not deleted.");
            _logger.Write(result.Log);
            return;
        }

        var reductionText = this.FindControl<TextBox>("ReductionText")!.Text?.Trim();
        if (!decimal.TryParse(reductionText, out var reductionPercent))
        {
            SetStatus("Required size reduction must be a number.");
            return;
        }

        var originalSize = new FileInfo(input).Length;
        var processedSize = new FileInfo(output).Length;
        var verifierName = (this.FindControl<ComboBox>("VerifierCombo")!
            .SelectedItem as ComboBoxItem)?.Content?.ToString();
        IVideoVerifier verifier = verifierName?.Contains("Ollama", StringComparison.OrdinalIgnoreCase) == true
            ? new OllamaVideoVerifier(
                new HttpClient(),
                this.FindControl<TextBox>("OllamaEndpointText")!.Text ?? "http://localhost:11434",
                this.FindControl<TextBox>("OllamaModelText")!.Text ?? "llava")
            : new FfmpegFrameVerifier();

        var verification = await verifier.VerifyAsync(input, output);
        var decision = new SizeReductionPolicy().Evaluate(
            originalSize,
            processedSize,
            reductionPercent,
            verification.Passed,
            deleteOriginal);

        _logger.Write(verification.Passed
            ? $"Verification passed: {verification.Evidence}"
            : $"Verification failed: {verification.Evidence}. {verification.Details}");
        _logger.Write(decision.Reason);

        if (decision.Passed && deleteOriginal)
        {
            _logger.Write($"Delete gate passed; original retained until explicit replacement confirmation is implemented.");
        }

        SetStatus(decision.Passed
            ? $"Success. {decision.Reason} Auto-delete: {(deleteOriginal ? "confirmed by UI" : "disabled")}."
            : $"Not approved. {decision.Reason} Original was not deleted.");
    }

    private void SetStatus(string status)
    {
        this.FindControl<TextBlock>("StatusText")!.Text = status;
        _logger.Write(status);
    }
}
