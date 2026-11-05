namespace BusinessOS.Domain.Enums;

// Stored as int - append only, never renumber.
public enum DeletedScope
{
    // "Delete for me": hidden only for Communication.DeletedByUserId (see MessageHiddenForUser).
    Local,
    // Soft-deleted for every CRM user.
    Everyone,
}
