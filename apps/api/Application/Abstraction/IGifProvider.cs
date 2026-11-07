namespace BusinessOS.Application.Abstraction;

// Url = the animated GIF (display); Mp4Url = the same animation as MP4 (smaller; this is what WhatsApp/Instagram accept, so
// it is the one to send). PreviewUrl = a small, cheap-to-load version for the picker grid.
public record GifItemDto(string Id, string PreviewUrl, string Url, string Mp4Url, int Width, int Height);

// Next = value for ?pos= to get the following page, null when there is none.
public record GifPageDto(IReadOnlyList<GifItemDto> Items, string? Next);

// Third-party GIF search proxied through our backend so the API key never reaches the browser.
public interface IGifProvider
{
    // False when no API key is configured: the endpoints answer 422 gifs_not_configured and capabilities say canSendGif=false.
    bool IsConfigured { get; }

    Task<GifPageDto> SearchAsync(string query, int limit, int offset, CancellationToken cancellationToken = default);

    Task<GifPageDto> TrendingAsync(int limit, int offset, CancellationToken cancellationToken = default);
}
