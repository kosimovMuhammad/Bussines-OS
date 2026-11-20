namespace BusinessOS.Domain.Enums;

public enum WorkflowActionType
{
    SendNotification,
    SendEmail,
    SendWhatsAppMessage,
    CreateTask,
    UpdateField,
    AssignOwner,

    // Repeat sale: opens a new deal for the same client (Deal records only).
    CreateDeal,
}
