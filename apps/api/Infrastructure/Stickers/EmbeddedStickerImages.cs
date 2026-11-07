using System.Reflection;
using BusinessOS.Application.Services;

namespace BusinessOS.Infrastructure.Stickers;

// Serves the built-in stickers from pre-rendered static WebP files (512x512, transparent, lossless, < 10 KB each) that are
// committed under Stickers/Assets and compiled into the assembly. Nothing is drawn at runtime, so no imaging library is needed.
public class EmbeddedStickerImages : IStickerImageFactory
{
    private static readonly Assembly Source = typeof(EmbeddedStickerImages).Assembly;

    public byte[] RenderWebp(StickerDefinition sticker)
    {
        var name = $"stickers/{sticker.Pack}.{sticker.Id}.webp";
        using var stream = Source.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Sticker file '{name}' is missing from the build");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}
