namespace BusinessOS.Domain.Enums;

public enum NotificationType
{
    DealAssigned,
    TaskAssigned,
    TaskDue,
    TaskOverdue,
    MentionInComment,
    LeadAssigned,
    PaymentReceived,
    InviteAccepted,
    RoleChanged,
    DealStageChanged,
    NewMessage,
    MissedCall,
    // Appended (never renumber): a call is ringing right now. Becomes MissedCall if nobody answers.
    IncomingCall,
    // Appended: a visitor filled in a website form.
    WebFormSubmitted,
    // Appended: a client booked a time online.
    BookingCreated,
}
