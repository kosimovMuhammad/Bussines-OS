namespace BusinessOS.Domain.Enums;

// Stored as int - append only, never renumber (Received=0, Sent=1, Failed=2, Queued=3 are live data).
public enum CommunicationStatus
{
    Received,
    Sent,
    Failed,
    Queued,
    Delivered,
    Read,
}
