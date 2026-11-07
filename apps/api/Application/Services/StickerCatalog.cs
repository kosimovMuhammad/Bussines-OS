namespace BusinessOS.Application.Services;

public record StickerDefinition(string Id, string Pack, string Emoji, string Name)
{
    public string StorageKey => $"stickers/{Pack}/{Id}.webp";
}

public record StickerPackDefinition(string Id, string Name, IReadOnlyList<StickerDefinition> Stickers);

// Our own built-in stickers: static 512x512 WebP pre-rendered files committed in Infrastructure/Stickers/Assets and seeded into
// storage at startup, so the chat's sticker picker works without third-party packs. Telegram and WhatsApp both accept static
// WebP stickers of this size (<= 100 KB); Instagram has no sticker API (only the heart) and refuses them (422).
public static class StickerCatalog
{
    public const int Size = 512;

    public static readonly IReadOnlyList<StickerPackDefinition> Packs =
    [
        new("smileys", "Smileys",
        [
            new("smile", "smileys", "😀", "Smile"),
            new("wink", "smileys", "😉", "Wink"),
            new("laugh", "smileys", "😆", "Laugh"),
            new("sad", "smileys", "😢", "Sad"),
            new("surprised", "smileys", "😮", "Surprised"),
            new("cool", "smileys", "😎", "Cool"),
        ]),
        new("business", "Business",
        [
            new("heart", "business", "❤️", "Heart"),
            new("star", "business", "⭐", "Star"),
            new("check", "business", "✅", "Done"),
            new("cross", "business", "❌", "No"),
            new("envelope", "business", "✉️", "Mail"),
            new("clock", "business", "🕒", "Wait"),
        ]),
    ];

    public static StickerDefinition? Find(string id) =>
        Packs.SelectMany(p => p.Stickers).FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)
            || string.Equals($"{s.Pack}/{s.Id}", id, StringComparison.OrdinalIgnoreCase));
}

public record StickerDto(string Id, string Pack, string Emoji, string Name, string Url, string MimeType, int Width, int Height);

public record StickerPackDto(string Id, string Name, IReadOnlyList<StickerDto> Stickers);

// Returns the pre-rendered WebP bytes of a catalog sticker (embedded files in Infrastructure).
public interface IStickerImageFactory
{
    byte[] RenderWebp(StickerDefinition sticker);
}
