namespace BusinessOS.Application.Services;

// Shared by WhatsAppService/InstagramService/TelegramService so the NewMessage notification
// body never carries a full essay - just enough to recognize the conversation from the bell.
public static class InboundMessagePreview
{
    private const int MaxLength = 120;

    // The conversation-list preview of a message: its text, else a label for its first attachment (media-only messages).
    public static string For(BusinessOS.Domain.Entities.Communication message)
    {
        if (!string.IsNullOrWhiteSpace(message.Content))
        {
            return Truncate(message.Content);
        }

        var attachment = message.Attachments.FirstOrDefault();
        return attachment is null ? string.Empty : attachment.Type switch
        {
            BusinessOS.Domain.Enums.MessageAttachmentType.Image => "[Photo]",
            BusinessOS.Domain.Enums.MessageAttachmentType.Video => "[Video]",
            BusinessOS.Domain.Enums.MessageAttachmentType.Audio => "[Audio]",
            BusinessOS.Domain.Enums.MessageAttachmentType.Voice => "[Voice message]",
            BusinessOS.Domain.Enums.MessageAttachmentType.Sticker => "[Sticker]",
            BusinessOS.Domain.Enums.MessageAttachmentType.Link => "[Link]",
            _ => string.IsNullOrWhiteSpace(attachment.FileName) ? "[File]" : "[File] " + attachment.FileName,
        };
    }

    public static string Truncate(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= MaxLength ? trimmed : trimmed[..MaxLength].TrimEnd() + "…";
    }
}
