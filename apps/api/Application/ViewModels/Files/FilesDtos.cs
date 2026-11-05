using FluentValidation;

namespace BusinessOS.Application.ViewModels.Files;

public static class FilePurposes
{
    public const string MessageAttachment = "message-attachment";
}

// Purpose = "message-attachment" prepares a file for a chat message instead of attaching it to a contact/deal/invoice:
// then ConversationId is required (its channel decides the limits), SizeBytes lets the size be checked BEFORE uploading
// and Kind ("voice", "sticker" or "file") overrides the type guessed from the MIME type.
public record PresignUploadRequest(
    string Filename, string MimeType, string? ContactId, string? DealId, string? InvoiceId,
    string? Purpose = null, string? ConversationId = null, long? SizeBytes = null, string? Kind = null);

public record PresignUploadResponse(string UploadUrl, string S3Key);

// For Purpose = "message-attachment": DurationSec/Width/Height/Waveform (base64 bytes) are optional hints from the
// client; the server fills duration + waveform for voice notes itself when ffmpeg is available.
public record ConfirmFileRequest(
    string S3Key, string Filename, string MimeType, int SizeBytes, string? ContactId, string? DealId, string? InvoiceId,
    string? Purpose = null, string? ConversationId = null, string? Kind = null,
    int? DurationSec = null, int? Width = null, int? Height = null, string? Waveform = null);

public record QueryFilesRequest(string? ContactId, string? DealId, string? InvoiceId);

public record FileAssetDto(
    string Id,
    string CompanyId,
    string? ContactId,
    string? DealId,
    string? InvoiceId,
    string UploadedById,
    string UploadedByName,
    string Filename,
    string MimeType,
    int SizeBytes,
    string? DownloadUrl,
    DateTime CreatedAt);

// Result of confirming a message attachment: pass `id` in SendMessageRequest.attachmentIds.
public record PendingAttachmentDto(
    string Id,
    string Type,
    string FileName,
    string MimeType,
    long SizeBytes,
    int? DurationSec,
    string? Waveform,
    int? Width,
    int? Height,
    string Url,
    DateTime ExpiresAt);

public class PresignUploadRequestValidator : AbstractValidator<PresignUploadRequest>
{
    public PresignUploadRequestValidator()
    {
        RuleFor(x => x.Filename).NotEmpty();
        RuleFor(x => x.MimeType).NotEmpty();
        RuleFor(x => x).Must(HasTarget)
            .WithMessage("At least one of contactId/dealId/invoiceId is required (or purpose=message-attachment with conversationId)");
    }

    private static bool HasTarget(PresignUploadRequest x) =>
        x.Purpose == FilePurposes.MessageAttachment
            ? !string.IsNullOrWhiteSpace(x.ConversationId)
            : x.ContactId is not null || x.DealId is not null || x.InvoiceId is not null;
}

public class ConfirmFileRequestValidator : AbstractValidator<ConfirmFileRequest>
{
    public ConfirmFileRequestValidator()
    {
        RuleFor(x => x.S3Key).NotEmpty();
        RuleFor(x => x.Filename).NotEmpty();
        RuleFor(x => x.MimeType).NotEmpty();
        RuleFor(x => x.SizeBytes).GreaterThanOrEqualTo(1);
        RuleFor(x => x).Must(HasTarget)
            .WithMessage("At least one of contactId/dealId/invoiceId is required (or purpose=message-attachment with conversationId)");
    }

    private static bool HasTarget(ConfirmFileRequest x) =>
        x.Purpose == FilePurposes.MessageAttachment
            ? !string.IsNullOrWhiteSpace(x.ConversationId)
            : x.ContactId is not null || x.DealId is not null || x.InvoiceId is not null;
}

public record FileVersionDto(
    string Id,
    int VersionNumber,
    string Filename,
    string MimeType,
    int SizeBytes,
    string UploadedById,
    string UploadedByName,
    DateTime CreatedAt);

public record RestoreFileVersionRequest(string VersionId);

public class RestoreFileVersionRequestValidator : AbstractValidator<RestoreFileVersionRequest>
{
    public RestoreFileVersionRequestValidator()
    {
        RuleFor(x => x.VersionId).NotEmpty();
    }
}
