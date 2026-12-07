using System.Buffers.Binary;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Text.Json;

namespace FileVersionKeeper.Core;

public sealed record VerificationResult(bool Passed, string Method, string Evidence, string? Details);

public interface IVideoVerifier
{
    Task<VerificationResult> VerifyAsync(string originalPath, string processedPath, CancellationToken cancellationToken = default);
}

public sealed class FfmpegFrameVerifier : IVideoVerifier
{
    private const string Method = "FFmpeg adaptive frame comparison";
    private readonly VideoFrameSampler _sampler;
    private readonly double _minimumMatchPercent;

    public FfmpegFrameVerifier(string ffmpegExecutable = "ffmpeg", string ffprobeExecutable = "ffprobe",
        double minimumMatchPercent = 92, VideoVerificationSettings? settings = null,
        IMediaProbe? probe = null, IBinaryProcessRunner? runner = null)
    {
        if (!double.IsFinite(minimumMatchPercent) || minimumMatchPercent < 0 || minimumMatchPercent > 100)
            throw new ArgumentOutOfRangeException(nameof(minimumMatchPercent));
        _sampler = new(ffmpegExecutable, ffprobeExecutable, settings, probe, runner);
        _minimumMatchPercent = minimumMatchPercent;
    }

    public async Task<VerificationResult> VerifyAsync(string originalPath, string processedPath, CancellationToken cancellationToken = default)
    {
        var evidence = new List<string>();
        try
        {
            var durations = await _sampler.ProbeAsync(originalPath, processedPath, cancellationToken);
            var allPassed = true;
            foreach (var (name, fraction) in VideoFrameSampler.Samples)
            {
                var nominal = Math.Min(durations.Original, durations.Processed) * fraction;
                var best = double.NegativeInfinity;
                var bestSource = 0d;
                var bestOutput = 0d;
                var attempts = 0;
                var passed = false;
                foreach (var sourceTime in _sampler.Timestamps(nominal, durations.Original))
                {
                    var source = await _sampler.ExtractAsync(originalPath, sourceTime, cancellationToken);
                    if (source is null) continue;
                    foreach (var outputTime in _sampler.Timestamps(sourceTime, durations.Processed))
                    {
                        var output = await _sampler.ExtractAsync(processedPath, outputTime, cancellationToken);
                        attempts++;
                        if (output is null) continue;
                        var score = FrameSimilarity.Score(source, output, _sampler.Settings.Width, _sampler.Settings.Height);
                        if (score > best) (best, bestSource, bestOutput) = (score, sourceTime, outputTime);
                        if (score >= _minimumMatchPercent / 100) { passed = true; break; }
                    }
                    if (passed) break;
                }
                allPassed &= passed;
                evidence.Add(double.IsNegativeInfinity(best)
                    ? $"{name}: no frame pair; attempts={attempts}"
                    : $"{name}: source={bestSource:F3}s output={bestOutput:F3}s SSIM={best:F4} required={_minimumMatchPercent / 100:F4} attempts={attempts} {(passed ? "passed" : "failed")}");
            }
            return new(allPassed, Method, string.Join("; ", evidence), null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return new(false, Method, string.Join("; ", evidence), ex.Message);
        }
    }
}

public sealed class OllamaVideoVerifier : IVideoVerifier
{
    private readonly HttpClient _httpClient;
    private readonly Uri _endpoint;
    private readonly string _model;
    private readonly VideoFrameSampler _sampler;

    public OllamaVideoVerifier(HttpClient httpClient, string endpoint, string model,
        string ffmpegExecutable = "ffmpeg", string ffprobeExecutable = "ffprobe", VideoVerificationSettings? settings = null,
        IMediaProbe? probe = null, IBinaryProcessRunner? runner = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || !uri.IsLoopback || uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("Ollama endpoint must be a local loopback HTTP(S) URL.", nameof(endpoint));
        if (string.IsNullOrWhiteSpace(model)) throw new ArgumentException("A vision model is required.", nameof(model));
        _endpoint = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/api/generate");
        _model = model;
        _sampler = new(ffmpegExecutable, ffprobeExecutable, settings, probe, runner);
    }

    public async Task<VerificationResult> VerifyAsync(string originalPath, string processedPath, CancellationToken cancellationToken = default)
    {
        var evidence = new List<string>();
        try
        {
            var durations = await _sampler.ProbeAsync(originalPath, processedPath, cancellationToken);
            var allPassed = true;
            foreach (var (name, fraction) in VideoFrameSampler.Samples)
            {
                var nominal = Math.Min(durations.Original, durations.Processed) * fraction;
                var attempts = 0;
                var passed = false;
                double matchedSource = 0, matchedOutput = 0;
                foreach (var sourceTime in _sampler.Timestamps(nominal, durations.Original))
                {
                    var source = await _sampler.ExtractAsync(originalPath, sourceTime, cancellationToken);
                    if (source is null) continue;
                    foreach (var outputTime in _sampler.Timestamps(sourceTime, durations.Processed))
                    {
                        var output = await _sampler.ExtractAsync(processedPath, outputTime, cancellationToken);
                        attempts++;
                        if (output is null) continue;
                        passed = await CompareAsync(source, output, cancellationToken);
                        if (passed) { matchedSource = sourceTime; matchedOutput = outputTime; break; }
                    }
                    if (passed) break;
                }
                allPassed &= passed;
                evidence.Add(passed ? $"{name}: source={matchedSource:F3}s output={matchedOutput:F3}s attempts={attempts} passed" : $"{name}: no matching frame pair; attempts={attempts} failed");
            }
            return new(allPassed, "Ollama", string.Join("; ", evidence), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return new(false, "Ollama", string.Join("; ", evidence), "Provider timed out."); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception or NotSupportedException or HttpRequestException or JsonException)
        {
            return new(false, "Ollama", string.Join("; ", evidence), ex.Message);
        }
    }

    private async Task<bool> CompareAsync(byte[] source, byte[] output, CancellationToken token)
    {
        var request = new
        {
            model = _model,
            prompt = "Compare the first image (original video) with the second image (processed video). Are they the same visual frame allowing encoding and small timing differences? Return only a JSON object with one boolean property named passed.",
            images = new[] { Convert.ToBase64String(FrameSimilarity.ToPng(source, _sampler.Settings.Width, _sampler.Settings.Height)), Convert.ToBase64String(FrameSimilarity.ToPng(output, _sampler.Settings.Width, _sampler.Settings.Height)) },
            format = new { type = "object", properties = new { passed = new { type = "boolean" } }, required = new[] { "passed" }, additionalProperties = false },
            stream = false
        };
        using var response = await _httpClient.PostAsJsonAsync(_endpoint, request, token);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("Ollama response must be an object.");
        var responses = document.RootElement.EnumerateObject().Where(p => p.Name == "response").ToArray();
        var completion = document.RootElement.EnumerateObject().Where(p => p.Name == "done").ToArray();
        if (responses.Length != 1 || responses[0].Value.ValueKind != JsonValueKind.String ||
            completion.Length > 1 || (completion.Length == 1 && completion[0].Value.ValueKind != JsonValueKind.True))
            throw new JsonException("Ollama response must contain a response string.");
        using var verdict = JsonDocument.Parse(responses[0].Value.GetString()!);
        if (verdict.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Verdict must be an object.");
        var properties = verdict.RootElement.EnumerateObject().ToArray();
        if (properties.Length != 1 || properties[0].Name != "passed" || properties[0].Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new JsonException("Verdict must contain exactly one boolean passed property.");
        return properties[0].Value.GetBoolean();
    }
}

internal static class FrameSimilarity
{
    internal static double Score(byte[] a, byte[] b, int width, int height)
    {
        const double c1 = 6.5025, c2 = 58.5225;
        double total = 0;
        for (var y = 0; y < height; y += 8)
        for (var x = 0; x < width; x += 8)
        {
            double sumA = 0, sumB = 0, sumAA = 0, sumBB = 0, sumAB = 0;
            for (var dy = 0; dy < 8; dy++)
            for (var dx = 0; dx < 8; dx++)
            {
                var index = (y + dy) * width + x + dx;
                double av = a[index], bv = b[index];
                sumA += av; sumB += bv; sumAA += av * av; sumBB += bv * bv; sumAB += av * bv;
            }
            var meanA = sumA / 64; var meanB = sumB / 64;
            var varianceA = sumAA / 64 - meanA * meanA; var varianceB = sumBB / 64 - meanB * meanB;
            var covariance = sumAB / 64 - meanA * meanB;
            total += ((2 * meanA * meanB + c1) * (2 * covariance + c2)) /
                     ((meanA * meanA + meanB * meanB + c1) * (varianceA + varianceB + c2));
        }
        return total / (width / 8 * (height / 8));
    }

    internal static byte[] ToPng(byte[] gray, int width, int height)
    {
        using var result = new MemoryStream();
        result.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;
        WriteChunk(result, "IHDR"u8, header);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        for (var y = 0; y < height; y++)
        {
            zlib.WriteByte(0);
            zlib.Write(gray, y * width, width);
        }
        WriteChunk(result, "IDAT"u8, compressed.ToArray());
        WriteChunk(result, "IEND"u8, []);
        return result.ToArray();
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        stream.Write(number);
        stream.Write(type);
        stream.Write(data);
        uint crc = 0xffffffff;
        foreach (var value in type) crc = UpdateCrc(crc, value);
        foreach (var value in data) crc = UpdateCrc(crc, value);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
        stream.Write(number);
    }

    private static uint UpdateCrc(uint crc, byte value)
    {
        crc ^= value;
        for (var i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) == 1 ? 0xedb88320u : 0);
        return crc;
    }
}
