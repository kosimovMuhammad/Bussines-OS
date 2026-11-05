namespace BusinessOS.Domain.Enums;

// Stored as int - append only, never renumber.
public enum CallStatus
{
    Ringing = 0,
    Accepted = 1,
    Rejected = 2,
    // Nobody picked up: timeout, the caller hung up while it rang, or the callee was offline.
    Missed = 3,
    Ended = 4,
    // The callee was already in another call.
    Busy = 5,
}
