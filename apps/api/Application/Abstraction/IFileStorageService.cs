namespace BusinessOS.Application.Abstraction;

public interface IFileStorageService
{
    string BuildKey(string companyId, string filename);
    string GetPresignedUploadUrl(string key, string mimeType);
    string GetPresignedDownloadUrl(string key);

    // A download URL an OUTSIDE service can fetch (Meta pulls Instagram media from it). For S3 that is the
    // presigned URL; local disk storage builds it on PUBLIC_URL (the tunnel), never on the request's localhost.
    string GetExternalDownloadUrl(string key) => GetPresignedDownloadUrl(key);
    Task UploadAsync(string key, byte[] content, string mimeType, CancellationToken cancellationToken = default);
    Task DeleteAsync(string key, CancellationToken cancellationToken = default);

    // Raw bytes of a stored object (null when it does not exist) and its size - needed to push attachments to
    // providers that take uploads (Telegram, WhatsApp) and to verify what a client claimed to have uploaded.
    Task<byte[]?> DownloadAsync(string key, CancellationToken cancellationToken = default);

    Task<long?> GetSizeAsync(string key, CancellationToken cancellationToken = default);
}
