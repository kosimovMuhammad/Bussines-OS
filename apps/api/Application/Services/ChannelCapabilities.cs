using BusinessOS.Domain.Enums;

namespace BusinessOS.Application.Services;

public record ChannelCapabilitiesDto(
    string Channel,
    bool CanEditLocal,
    bool CanDeleteLocal,
    bool CanEditForCustomer,
    bool CanDeleteForCustomer,
    bool CanReact,
    bool CanReply,
    bool CanPin,
    bool CanForward,
    bool CanSendSticker,
    bool CanSendVoice,
    bool CanSendImage,
    bool CanSendVideo,
    bool CanSendFile,
    int MaxFileSizeMb,
    bool HasMessagingWindow,
    bool CanSendGif = false);

// What each provider's API lets us do, checked against the official docs on 2026-11-06 (see
// docs/CHANNEL_CAPABILITIES.md for the sources and caveats). "Local" = only inside the CRM; "ForCustomer" =
// the change also reaches the customer's app. Pin is always CRM-side (no provider sync).
public static class ChannelCapabilities
{
    public static ChannelCapabilitiesDto For(CommunicationChannel channel) => channel switch
    {
        //                                  editLoc delLoc editCus delCus react reply  pin  fwd  sticker voice image video file  MB   window
        CommunicationChannel.Telegram => New("Telegram", true, true, true, true, true, true, true, true, true, true, true, true, true, 50, false),
        CommunicationChannel.Whatsapp => New("Whatsapp", true, true, false, false, true, true, true, true, true, true, true, true, true, 100, true),
        // voice: sent as an M4A "audio" attachment (converted with ffmpeg); there is no unsend in the Instagram API.
        CommunicationChannel.Instagram => New("Instagram", true, true, false, false, true, true, true, true, false, true, true, true, true, 25, true),
        CommunicationChannel.Email => New("Email", true, true, false, false, false, true, true, true, false, false, true, true, true, 25, false),
        CommunicationChannel.Sms => New("Sms", true, true, false, false, false, false, true, true, false, false, false, false, false, 0, false),
        _ => New(channel.ToString(), true, true, false, false, false, false, true, true, false, false, false, false, false, 0, false),
    };

    // The static table narrowed by what this server can actually do right now: GIFs need a GIPHY key, voice notes need ffmpeg
    // (Telegram/WhatsApp want OGG/Opus, browsers record WebM/MP4).
    public static ChannelCapabilitiesDto Effective(CommunicationChannel channel, bool gifsConfigured, bool voiceTranscoderAvailable)
    {
        var caps = For(channel);
        return caps with { CanSendGif = caps.CanSendGif && gifsConfigured, CanSendVoice = caps.CanSendVoice && voiceTranscoderAvailable };
    }

    private static ChannelCapabilitiesDto New(string channel, bool editLocal, bool deleteLocal, bool editForCustomer, bool deleteForCustomer, bool react, bool reply,
        bool pin, bool forward, bool sticker, bool voice, bool image, bool video, bool file, int maxFileSizeMb, bool window) =>
        new(channel, editLocal, deleteLocal, editForCustomer, deleteForCustomer, react, reply, pin, forward, sticker, voice, image, video, file, maxFileSizeMb, window,
            CanSendGif: channel is "Telegram" or "Whatsapp" or "Instagram"); // GIFs go out as MP4 video; the endpoint also needs a GIPHY key (see CommunicationsController)
}
