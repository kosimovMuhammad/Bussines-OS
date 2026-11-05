namespace BusinessOS.Application.Abstraction;

// Downloads a customer's avatar from a provider CDN (https only, size-capped, image/* only).
public interface IRemoteImageDownloader
{
    Task<(byte[] Content, string MimeType)?> DownloadAsync(string url, long maxBytes, CancellationToken cancellationToken = default);
}
