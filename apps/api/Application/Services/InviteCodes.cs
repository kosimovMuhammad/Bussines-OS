namespace BusinessOS.Application.Services;

// Invite codes: a 6-digit code mailed to the invited person, typed on /accept-invite together with their email.
// People open an invite days later, so it lives a week; it is guessable, so it is burned after a few wrong tries
// (the inviter or the "send a new code" button then issues a fresh one). Login attempts are also rate-limited per IP.
public static class InviteCodes
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);
    public const int MaxAttempts = 5;
}
