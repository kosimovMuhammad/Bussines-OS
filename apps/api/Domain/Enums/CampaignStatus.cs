namespace BusinessOS.Domain.Enums;

public enum CampaignStatus
{
    Sending,
    Completed,
    Cancelled,
}

public enum CampaignRecipientStatus
{
    Pending,
    Sent,
    Failed,
    Skipped,
}
