using BusinessOS.Application.Services;
using BusinessOS.Domain.Enums;
using BusinessOS.Infrastructure.Files;
using BusinessOS.Tests.TestSupport;
using Microsoft.Extensions.Logging;

namespace BusinessOS.Tests.Unit;

public class FfmpegCapabilityTests
{
    [Theory]
    [InlineData(CommunicationChannel.Telegram)]
    [InlineData(CommunicationChannel.Whatsapp)]
    public void VoiceCapability_FollowsFfmpegAvailability(CommunicationChannel channel)
    {
        Assert.True(ChannelCapabilities.Effective(channel, true, voiceTranscoderAvailable: true).CanSendVoice);
        Assert.False(ChannelCapabilities.Effective(channel, true, voiceTranscoderAvailable: false).CanSendVoice);
        Assert.True(ChannelCapabilities.Effective(channel, true, false).CanSendImage); // other capabilities untouched
    }

    [Fact]
    public void ChannelsWithoutVoiceStayFalse_AndGifsStillNeedAKey()
    {
        Assert.False(ChannelCapabilities.Effective(CommunicationChannel.Email, true, true).CanSendVoice);
        Assert.False(ChannelCapabilities.Effective(CommunicationChannel.Telegram, gifsConfigured: false, voiceTranscoderAvailable: true).CanSendGif);
    }

    [Theory]
    [InlineData(false, LogLevel.Warning)]
    [InlineData(true, LogLevel.Information)]
    public async Task Startup_LogsAClearMessageAboutFfmpeg(bool available, LogLevel expected)
    {
        var logger = new CapturingLogger<FfmpegStartupCheck>();

        await new FfmpegStartupCheck(new FakeAudioTranscoder { IsAvailable = available }, logger).StartAsync(default);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(expected, entry.Level);
        if (!available)
        {
            Assert.Contains("ffmpeg was NOT found", entry.Message);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
