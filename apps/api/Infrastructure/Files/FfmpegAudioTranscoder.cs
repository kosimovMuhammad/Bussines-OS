using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Infrastructure.Files;

// ffmpeg-backed IAudioTranscoder. ffmpeg is found via FFMPEG_PATH, else the PATH. Files go through temp files in
// a private temp directory (ffmpeg needs seekable input for MP4/WebM); the arguments are fixed - no user-controlled
// text ever reaches the command line.
public partial class FfmpegAudioTranscoder(IConfiguration configuration, ILogger<FfmpegAudioTranscoder> logger) : IAudioTranscoder
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
    private readonly Lazy<string?> ffmpeg = new(() => Locate(configuration["FFMPEG_PATH"]));

    public bool IsAvailable => ffmpeg.Value is not null;

    public async Task<byte[]?> ToOggOpusAsync(byte[] input, CancellationToken cancellationToken = default)
    {
        if (ffmpeg.Value is not { } exe)
        {
            return null;
        }

        return await WithTempAsync(input, async (inPath, dir) =>
        {
            var outPath = Path.Combine(dir, "out.ogg");
            var (code, _) = await RunAsync(exe, ["-y", "-i", inPath, "-vn", "-c:a", "libopus", "-b:a", "32k", "-ar", "48000", "-ac", "1", outPath], cancellationToken);
            return code == 0 && File.Exists(outPath) ? await File.ReadAllBytesAsync(outPath, cancellationToken) : null;
        });
    }

    public async Task<byte[]?> ToM4aAsync(byte[] input, CancellationToken cancellationToken = default)
    {
        if (ffmpeg.Value is not { } exe)
        {
            return null;
        }

        return await WithTempAsync(input, async (inPath, dir) =>
        {
            var outPath = Path.Combine(dir, "out.m4a");
            var (code, _) = await RunAsync(exe, ["-y", "-i", inPath, "-vn", "-c:a", "aac", "-b:a", "64k", "-ar", "44100", "-ac", "1", "-movflags", "+faststart", outPath], cancellationToken);
            return code == 0 && File.Exists(outPath) ? await File.ReadAllBytesAsync(outPath, cancellationToken) : null;
        });
    }

    public async Task<AudioInfo?> AnalyzeAsync(byte[] input, CancellationToken cancellationToken = default)
    {
        if (ffmpeg.Value is not { } exe)
        {
            return null;
        }

        return await WithTempAsync(input, async (inPath, dir) =>
        {
            var pcmPath = Path.Combine(dir, "out.pcm");
            var (code, stderr) = await RunAsync(exe, ["-y", "-i", inPath, "-vn", "-ac", "1", "-ar", "8000", "-f", "s16le", pcmPath], cancellationToken);
            if (code != 0 || !File.Exists(pcmPath))
            {
                return null;
            }

            var pcm = await File.ReadAllBytesAsync(pcmPath, cancellationToken);
            var seconds = DurationRegex().Match(stderr) is { Success: true } m
                ? (int)Math.Round(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 3600 + int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) * 60 + double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture))
                : (int)Math.Round(pcm.Length / 2 / 8000.0);
            return new AudioInfo(Math.Max(1, seconds), AudioWaveform.FromPcm16(pcm));
        });
    }

    private async Task<T?> WithTempAsync<T>(byte[] input, Func<string, string, Task<T?>> work)
    {
        var dir = Path.Combine(Path.GetTempPath(), "bos-audio-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var inPath = Path.Combine(dir, "in.bin");
            await File.WriteAllBytesAsync(inPath, input);
            return await work(inPath, dir);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            logger.LogWarning(ex, "ffmpeg processing failed");
            return default;
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // temp cleanup is best effort
            }
        }
    }

    private static async Task<(int ExitCode, string StdErr)> RunAsync(string exe, IEnumerable<string> args, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(exe) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException("ffmpeg did not start");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("ffmpeg timed out");
        }

        await stdout;
        return (process.ExitCode, await stderr);
    }

    private static string? Locate(string? configured)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            candidates.Add(configured);
        }

        var name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            candidates.Add(Path.Combine(dir, name));
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    [GeneratedRegex(@"Duration: (\d+):(\d+):(\d+(?:\.\d+)?)")]
    private static partial Regex DurationRegex();
}
