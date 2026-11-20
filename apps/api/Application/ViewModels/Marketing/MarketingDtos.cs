using BusinessOS.Domain.Enums;
using FluentValidation;

namespace BusinessOS.Application.ViewModels.Marketing;

// ---- campaigns ----

/// <summary>Who receives a campaign. Every filter given must match; ContactIds (when given) narrows to those contacts.</summary>
public record CampaignAudienceDto(
    IReadOnlyList<string>? Tags = null,
    string? BranchId = null,
    string? OwnerId = null,
    string? ClientCompanyId = null,
    IReadOnlyList<string>? ContactIds = null);

public record CampaignPreviewRequest(CommunicationChannel Channel, CampaignAudienceDto Audience);

/// <summary>ChannelProblem: no_sms_account / no_whatsapp_account / no_email_account / no_telegram_account / channel_not_supported.</summary>
public record CampaignPreviewDto(int Matched, int Reachable, int Unreachable, IReadOnlyList<string> Sample, string? ChannelProblem);

public record CreateCampaignRequest(string Name, CommunicationChannel Channel, string? Subject, string Text, CampaignAudienceDto Audience);

public record CampaignDto(
    string Id,
    string Name,
    CommunicationChannel Channel,
    string? Subject,
    string Text,
    CampaignStatus Status,
    string CreatedById,
    string? CreatedByName,
    int Total,
    int Sent,
    int Failed,
    int Skipped,
    int Pending,
    DateTime CreatedAt,
    DateTime? CompletedAt);

public record CampaignRecipientDto(string Id, string ContactId, string ContactName, CampaignRecipientStatus Status, string? Error, DateTime? SentAt);

public record CampaignDetailDto(CampaignDto Campaign, IReadOnlyList<CampaignRecipientDto> Recipients);

// ---- web forms ----

public record WebFormInput(
    string Name,
    string Title,
    string? Description,
    string ButtonText,
    string SuccessMessage,
    bool AskEmail,
    bool AskPhone,
    bool AskCompany,
    bool AskMessage,
    bool CreateDeal,
    string? PipelineId,
    string? StageId,
    string? OwnerId,
    string? Tag,
    string Color,
    bool IsActive);

public record WebFormDto(
    string Id,
    string Name,
    string PublicKey,
    string Title,
    string? Description,
    string ButtonText,
    string SuccessMessage,
    bool AskEmail,
    bool AskPhone,
    bool AskCompany,
    bool AskMessage,
    bool CreateDeal,
    string? PipelineId,
    string? StageId,
    string? OwnerId,
    string? Tag,
    string Color,
    bool IsActive,
    int Submissions,
    DateTime? LastSubmissionAt,
    DateTime CreatedAt);

/// <summary>What the public page needs to draw the form; nothing internal.</summary>
public record PublicWebFormDto(
    string Title,
    string? Description,
    string ButtonText,
    string SuccessMessage,
    bool AskEmail,
    bool AskPhone,
    bool AskCompany,
    bool AskMessage,
    string Color,
    string CompanyName);

/// <summary>Website is a honeypot: people never see it, bots fill it in.</summary>
public record WebFormSubmitRequest(
    string Name,
    string? Phone,
    string? Email,
    string? Company,
    string? Message,
    string? Website,
    string? PageUrl,
    string? UtmSource,
    string? UtmMedium,
    string? UtmCampaign);

public record WebFormSubmitResultDto(string Message);

public class CampaignAudienceValidator : AbstractValidator<CampaignAudienceDto>
{
    public CampaignAudienceValidator()
    {
        RuleFor(x => x.Tags!.Count).LessThanOrEqualTo(20).When(x => x.Tags is not null);
        RuleFor(x => x.ContactIds!.Count).InclusiveBetween(1, 5000).When(x => x.ContactIds is not null);
    }
}

public class CampaignPreviewRequestValidator : AbstractValidator<CampaignPreviewRequest>
{
    public CampaignPreviewRequestValidator()
    {
        RuleFor(x => x.Audience).NotNull().SetValidator(new CampaignAudienceValidator());
    }
}

public class CreateCampaignRequestValidator : AbstractValidator<CreateCampaignRequest>
{
    public CreateCampaignRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Text).NotEmpty().MaximumLength(4000);
        RuleFor(x => x.Subject).NotEmpty().MaximumLength(300).When(x => x.Channel == CommunicationChannel.Email);
        RuleFor(x => x.Audience).NotNull().SetValidator(new CampaignAudienceValidator());
    }
}

public class WebFormInputValidator : AbstractValidator<WebFormInput>
{
    public WebFormInputValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Title).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Description).MaximumLength(1000);
        RuleFor(x => x.ButtonText).NotEmpty().MaximumLength(60);
        RuleFor(x => x.SuccessMessage).NotEmpty().MaximumLength(500);
        RuleFor(x => x).Must(x => x.AskPhone || x.AskEmail).WithMessage("The form must ask for a phone or an email");
        RuleFor(x => x.Tag).MaximumLength(50);
        RuleFor(x => x.Color).Matches("^#[0-9A-Fa-f]{6}$").WithMessage("color must look like #8B1E1E");
    }
}

public class WebFormSubmitRequestValidator : AbstractValidator<WebFormSubmitRequest>
{
    public WebFormSubmitRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(100);
        RuleFor(x => x.Phone).MaximumLength(30).Matches(@"^[+\d\s()\-]{7,30}$").When(x => !string.IsNullOrWhiteSpace(x.Phone))
            .WithMessage("Invalid phone number");
        RuleFor(x => x.Email).MaximumLength(200).EmailAddress().When(x => !string.IsNullOrWhiteSpace(x.Email));
        RuleFor(x => x.Company).MaximumLength(200);
        RuleFor(x => x.Message).MaximumLength(2000);
        RuleFor(x => x.PageUrl).MaximumLength(500);
        RuleFor(x => x.UtmSource).MaximumLength(100);
        RuleFor(x => x.UtmMedium).MaximumLength(100);
        RuleFor(x => x.UtmCampaign).MaximumLength(100);
    }
}
