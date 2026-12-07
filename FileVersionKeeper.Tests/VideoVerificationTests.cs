using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using FileVersionKeeper.Core;

namespace FileVersionKeeper.Tests;

public sealed class VideoVerificationTests
{
    private static readonly VideoVerificationSettings Settings = new(8, 8, 0.25, 1);

    [Fact]
    public async Task AlgorithmRetriesMissingAndMisalignedFramesAndReportsEverySample()
    {
        using var files = new VideoFiles();
        var calls = new List<(string Path, double Time)>();
        var runner = new FakeRunner((path, time) =>
        {
            calls.Add((path, time));
            if (path == files.Original && time == 1) return [];
            if (path == files.Processed && time == 1.25) return Frame(220);
            return Frame(80);
        });
        var verifier = new FfmpegFrameVerifier(settings: Settings, probe: new FakeProbe(), runner: runner);

        var result = await verifier.VerifyAsync(files.Original, files.Processed);

        Assert.True(result.Passed, result.Details);
        Assert.Contains("beginning: source=1.250s output=1.500s", result.Evidence);
        Assert.Contains("middle:", result.Evidence);
        Assert.Contains("end:", result.Evidence);
        Assert.Contains(calls, c => c.Path == files.Original && c.Time == 1);
        Assert.Contains(calls, c => c.Path == files.Processed && c.Time == 1.5);
    }

    [Fact]
    public async Task AlgorithmFailsWhenOnlyOneSampleDiffers()
    {
        using var files = new VideoFiles();
        var runner = new FakeRunner((path, time) => path == files.Processed && time > 4 && time < 6 ? Frame(220) : Frame(80));
        var verifier = new FfmpegFrameVerifier(settings: Settings, probe: new FakeProbe(), runner: runner);

        var result = await verifier.VerifyAsync(files.Original, files.Processed);

        Assert.False(result.Passed);
        Assert.Contains("middle:", result.Evidence);
        Assert.Contains("failed", result.Evidence);
        Assert.Contains("end:", result.Evidence);
    }

    [Fact]
    public async Task AlgorithmFailsForBadDurationAndFailedFrameProcess()
    {
        using var files = new VideoFiles();
        var runner = new FakeRunner((_, _) => Frame(80)) { ExitCode = 1 };
        var verifier = new FfmpegFrameVerifier(settings: Settings, probe: new FakeProbe(), runner: runner);
        var durationVerifier = new FfmpegFrameVerifier(settings: Settings, probe: new FakeProbe(10, 5), runner: runner);

        var failedProcess = await verifier.VerifyAsync(files.Original, files.Processed);
        var badDuration = await durationVerifier.VerifyAsync(files.Original, files.Processed);

        Assert.False(failedProcess.Passed);
        Assert.Contains("exit 1", failedProcess.Details);
        Assert.False(badDuration.Passed);
        Assert.Contains("durations differ", badDuration.Details);
    }

    [Fact]
    public async Task OllamaSendsActualPairedPngFramesAndRetriesNegativeVerdict()
    {
        using var files = new VideoFiles();
        var runner = new FakeRunner((path, _) => Frame(path == files.Original ? (byte)42 : (byte)45));
        var requests = new List<(byte[] Source, byte[] Output)>();
        using var client = new HttpClient(new FakeHandler(async request =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("vision", json.RootElement.GetProperty("model").GetString());
            Assert.Equal(JsonValueKind.Object, json.RootElement.GetProperty("format").ValueKind);
            var images = json.RootElement.GetProperty("images");
            requests.Add((Convert.FromBase64String(images[0].GetString()!), Convert.FromBase64String(images[1].GetString()!)));
            return Reply(requests.Count == 1 ? "{\"passed\":false}" : "{\"passed\":true}");
        }));
        var verifier = new OllamaVideoVerifier(client, "http://localhost:11434", "vision", settings: Settings, probe: new FakeProbe(), runner: runner);

        var result = await verifier.VerifyAsync(files.Original, files.Processed);

        Assert.True(result.Passed, result.Details);
        Assert.Equal(4, requests.Count);
        Assert.Equal(42, ReadFirstPixel(requests[0].Source));
        Assert.Equal(45, ReadFirstPixel(requests[0].Output));
        Assert.Contains("beginning: source=1.000s output=1.250s attempts=2", result.Evidence);
        Assert.Contains("middle:", result.Evidence);
        Assert.Contains("end:", result.Evidence);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"response\":null}")]
    [InlineData("{\"response\":\"{\\\"passed\\\":true}\",\"done\":false}")]
    [InlineData("{\"response\":\"{\\\"passed\\\":true}\",\"response\":\"{\\\"passed\\\":true}\"}")]
    [InlineData("{\"response\":\"{}\"}")]
    [InlineData("{\"response\":\"{\\\"passed\\\":true,\\\"extra\\\":1}\"}")]
    [InlineData("{\"response\":\"{\\\"passed\\\":true,\\\"passed\\\":true}\"}")]
    [InlineData("{\"response\":\"{\\\"passed\\\":\\\"true\\\"}\"}")]
    public async Task OllamaRejectsMalformedResponses(string body)
    {
        using var files = new VideoFiles();
        using var client = new HttpClient(new FakeHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) })));
        var verifier = new OllamaVideoVerifier(client, "http://localhost:11434", "vision", settings: Settings, probe: new FakeProbe(), runner: new FakeRunner((_, _) => Frame(80)));

        var result = await verifier.VerifyAsync(files.Original, files.Processed);

        Assert.False(result.Passed);
        Assert.NotNull(result.Details);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OllamaFailsClosedOnHttpErrorsAndTimeouts(bool timeout)
    {
        using var files = new VideoFiles();
        using var client = new HttpClient(new FakeHandler(_ => timeout
            ? Task.FromException<HttpResponseMessage>(new TaskCanceledException())
            : Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError))));
        var verifier = new OllamaVideoVerifier(client, "http://localhost", "vision", settings: Settings, probe: new FakeProbe(), runner: new FakeRunner((_, _) => Frame(80)));

        var result = await verifier.VerifyAsync(files.Original, files.Processed);

        Assert.False(result.Passed);
        Assert.NotNull(result.Details);
    }

    [Fact]
    public async Task OllamaMissingFramesNeverSendsUnpairedImages()
    {
        using var files = new VideoFiles();
        var requests = 0;
        using var client = new HttpClient(new FakeHandler(_ => { requests++; return Task.FromResult(Reply("{\"passed\":true}")); }));
        var verifier = new OllamaVideoVerifier(client, "http://localhost", "vision", settings: Settings, probe: new FakeProbe(), runner: new FakeRunner((path, _) => path == files.Processed ? [] : Frame(42)));

        var result = await verifier.VerifyAsync(files.Original, files.Processed);

        Assert.False(result.Passed);
        Assert.Equal(0, requests);
        Assert.Contains("end:", result.Evidence);
    }

    [Fact]
    public async Task BothProvidersPropagateCallerCancellation()
    {
        using var files = new VideoFiles();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var runner = new FakeRunner((_, _) => Frame(42));
        using var client = new HttpClient(new FakeHandler(_ => Task.FromResult(Reply("{\"passed\":true}"))));
        var algorithm = new FfmpegFrameVerifier(settings: Settings, probe: new FakeProbe(), runner: runner);
        var ollama = new OllamaVideoVerifier(client, "http://localhost", "vision", settings: Settings, probe: new FakeProbe(), runner: runner);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => algorithm.VerifyAsync(files.Original, files.Processed, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ollama.VerifyAsync(files.Original, files.Processed, cts.Token));
    }

    [Fact]
    public async Task OllamaPropagatesCancellationDuringHttpRequest()
    {
        using var files = new VideoFiles();
        using var cts = new CancellationTokenSource();
        var handler = new BlockingHandler();
        using var client = new HttpClient(handler);
        var verifier = new OllamaVideoVerifier(client, "http://localhost", "vision", settings: Settings,
            probe: new FakeProbe(), runner: new FakeRunner((_, _) => Frame(42)));
        var task = verifier.VerifyAsync(files.Original, files.Processed, cts.Token);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task BinaryRunnerCancellationKillsChild()
    {
        if (OperatingSystem.IsWindows()) return;
        using var files = new VideoFiles();
        var marker = Path.Combine(files.Directory, "pid");
        using var cts = new CancellationTokenSource();
        var runner = new BinaryProcessRunner();
        var task = runner.RunAsync("/bin/sh", ["-c", "echo $$ > \"$1\"; exec sleep 30", "sh", marker], 64, cts.Token);
        try
        {
            for (var i = 0; i < 100 && !File.Exists(marker); i++) await Task.Delay(20);
            Assert.True(File.Exists(marker));
            var pid = int.Parse(await File.ReadAllTextAsync(marker));

            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);

            Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
        }
        finally { cts.Cancel(); }
    }

    private static byte[] Frame(byte value) => Enumerable.Repeat(value, 64).ToArray();
    private static HttpResponseMessage Reply(string verdict) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { response = verdict }), Encoding.UTF8, "application/json") };
    private static byte ReadFirstPixel(byte[] png)
    {
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);
        var length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(33));
        using var input = new MemoryStream(png, 41, length);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        Assert.Equal(0, zlib.ReadByte());
        return (byte)zlib.ReadByte();
    }

    private sealed class VideoFiles : IDisposable
    {
        public string Directory { get; } = Path.Combine(Environment.CurrentDirectory, "verification-tests-" + Guid.NewGuid().ToString("N"));
        public string Original => Path.Combine(Directory, "original ; $.mkv");
        public string Processed => Path.Combine(Directory, "processed &.mkv");
        public VideoFiles() { System.IO.Directory.CreateDirectory(Directory); File.WriteAllText(Original, "source"); File.WriteAllText(Processed, "output"); }
        public void Dispose() => System.IO.Directory.Delete(Directory, true);
    }
    private sealed class FakeProbe(double originalDuration = 10, double processedDuration = 10) : IMediaProbe
    {
        public Task<VideoInfo> ProbeAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new VideoInfo(TimeSpan.FromSeconds(path.Contains("original") ? originalDuration : processedDuration), 1920, 1080));
        }
    }
    private sealed class FakeRunner(Func<string, double, byte[]> frame) : IBinaryProcessRunner
    {
        public int ExitCode { get; init; }
        public Task<BinaryProcessResult> RunAsync(string executable, IReadOnlyList<string> arguments, int outputLimit, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var args = arguments.ToList();
            var path = args[args.IndexOf("-i") + 1];
            var time = double.Parse(args[args.IndexOf("-ss") + 1], CultureInfo.InvariantCulture);
            Assert.Equal("scale=8:8:force_original_aspect_ratio=decrease,pad=8:8:(ow-iw)/2:(oh-ih)/2,setsar=1,format=gray", args[args.IndexOf("-vf") + 1]);
            Assert.Equal(64, outputLimit);
            return Task.FromResult(new BinaryProcessResult(ExitCode, frame(path, time), "test error"));
        }
    }
    private sealed class FakeHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
    private sealed class BlockingHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        }
    }
}
