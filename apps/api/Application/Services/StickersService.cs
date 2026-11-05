using BusinessOS.Application.Abstraction;

namespace BusinessOS.Application.Services;

public interface IStickersService
{
    IReadOnlyList<StickerPackDto> GetPacks();

    // Writes any catalog sticker that is not in storage yet. Idempotent; returns how many were written.
    Task<int> SeedAsync(CancellationToken cancellationToken = default);
}

public class StickersService(IFileStorageService storage, IStickerImageFactory images) : IStickersService
{
    public IReadOnlyList<StickerPackDto> GetPacks() => StickerCatalog.Packs
        .Select(p => new StickerPackDto(p.Id, p.Name, p.Stickers
            .Select(s => new StickerDto(s.Id, s.Pack, s.Emoji, s.Name, storage.GetPresignedDownloadUrl(s.StorageKey), "image/webp", StickerCatalog.Size, StickerCatalog.Size))
            .ToList()))
        .ToList();

    public async Task<int> SeedAsync(CancellationToken cancellationToken = default)
    {
        var written = 0;
        foreach (var sticker in StickerCatalog.Packs.SelectMany(p => p.Stickers))
        {
            if (await storage.GetSizeAsync(sticker.StorageKey, cancellationToken) is not null)
            {
                continue;
            }

            await storage.UploadAsync(sticker.StorageKey, images.RenderWebp(sticker), "image/webp", cancellationToken);
            written++;
        }

        return written;
    }
}
