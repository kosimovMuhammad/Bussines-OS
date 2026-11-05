namespace BusinessOS.Application.Abstraction;

// Duration (seconds) and amplitude waveform (base64 of 64 bytes, 0-255) of an audio file.
public record AudioInfo(int DurationSec, string Waveform);

// Voice notes: browsers record WebM/Opus or MP4/AAC, but WhatsApp wants OGG/Opus and chat UIs want a waveform.
// Backed by ffmpeg when it is installed (FFMPEG_PATH or on PATH); every method degrades to null when it is not,
// and callers answer with a clear 422 instead of failing mid-send.
public interface IAudioTranscoder
{
    bool IsAvailable { get; }

    Task<byte[]?> ToOggOpusAsync(byte[] input, CancellationToken cancellationToken = default);

    Task<AudioInfo?> AnalyzeAsync(byte[] input, CancellationToken cancellationToken = default);
}
