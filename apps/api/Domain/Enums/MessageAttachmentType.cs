namespace BusinessOS.Domain.Enums;

// Stored as int - append only, never renumber.
public enum MessageAttachmentType
{
    Image,
    Video,
    Audio,
    Voice,
    File,
    Sticker,
    // A shared post / link preview (Instagram share). No stored file: LinkUrl is the target.
    Link,
}
