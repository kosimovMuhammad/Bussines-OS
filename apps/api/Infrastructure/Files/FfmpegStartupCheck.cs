using BusinessOS.Application.Abstraction;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Infrastructure.Files;

// Logs once at startup whether ffmpeg was found (FFMPEG_PATH or PATH). Without it voice notes cannot be converted to OGG/Opus
// (Telegram/WhatsApp), so capabilities report canSendVoice=false and a voice send answers 422 voice_transcoder_unavailable.
public class FfmpegStartupCheck(IAudioTranscoder transcoder, ILogger<FfmpegStartupCheck> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (transcoder.IsAvailable)
        {
            logger.LogInformation("ffmpeg found: voice notes can be converted to OGG/Opus");
        }
        else
        {
            logger.LogWarning("ffmpeg was NOT found on PATH (and FFMPEG_PATH is not set or invalid): voice notes cannot be converted to OGG/Opus, "
                + "so capabilities report canSendVoice=false and sending a voice note answers 422 voice_transcoder_unavailable. Install ffmpeg or set FFMPEG_PATH");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
