using System.Security.Cryptography;
using System.Text;
using BusinessOS.Application.Abstraction;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace BusinessOS.Application.Services;

// Direction: Outgoing / Incoming. Outcome from the viewer's side: Answered | Missed (incoming, nobody picked up) |
// NoAnswer (outgoing, nobody picked up) | Rejected | Busy.
public record CallLogDto(
    string Id, string Direction, string OtherUserId, string OtherUserName, bool Video, string Outcome,
    DateTime StartedAt, DateTime? AnsweredAt, DateTime? EndedAt, int? DurationSec, string? EndReason,
    string CallerUserId = "", string CalleeUserId = "");

public record CallHistoryPageDto(IReadOnlyList<CallLogDto> Items, string? NextBefore, bool HasMore);

public record IceServerDto(IReadOnlyList<string> Urls, string? Username, string? Credential);

public record IceServersDto(IReadOnlyList<IceServerDto> IceServers, int TtlSeconds, DateTime ExpiresAt);

public interface ICallHistoryService
{
    Task<CallHistoryPageDto> ListAsync(string companyId, string userId, string? withUserId, string? before, int limit, CancellationToken cancellationToken = default, bool allCompany = false);
    IceServersDto GetIceServers(string userId);
}

public class CallHistoryService(IAppDbContext db, IConfiguration configuration) : ICallHistoryService
{
    public const int TtlSeconds = 3600;

    public async Task<CallHistoryPageDto> ListAsync(string companyId, string userId, string? withUserId, string? before, int limit, CancellationToken cancellationToken = default, bool allCompany = false)
    {
        limit = Math.Clamp(limit <= 0 ? 50 : limit, 1, 100);
        // allCompany (Owner/Admin, checked by the caller): every call of the company; otherwise only the caller's own calls.
        var query = db.CallLogs.Where(c => c.CompanyId == companyId && (allCompany || c.CallerUserId == userId || c.CalleeUserId == userId));
        if (!string.IsNullOrWhiteSpace(withUserId))
        {
            query = query.Where(c => c.CallerUserId == withUserId || c.CalleeUserId == withUserId);
        }

        if (!string.IsNullOrWhiteSpace(before))
        {
            var anchor = await db.CallLogs.Where(c => c.Id == before && c.CompanyId == companyId).Select(c => new { c.StartedAt, c.Id }).FirstOrDefaultAsync(cancellationToken);
            if (anchor is not null)
            {
                query = query.Where(c => c.StartedAt < anchor.StartedAt || (c.StartedAt == anchor.StartedAt && c.Id.CompareTo(anchor.Id) < 0));
            }
        }

        var rows = await query.Include(c => c.CallerUser).Include(c => c.CalleeUser)
            .OrderByDescending(c => c.StartedAt).ThenByDescending(c => c.Id).Take(limit + 1).ToListAsync(cancellationToken);
        var hasMore = rows.Count > limit;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        var items = rows.Select(c =>
        {
            // A call the viewer is not part of (Owner/Admin, allCompany) reads from the caller's side.
            var outgoing = c.CalleeUserId != userId;
            var other = outgoing ? c.CalleeUser : c.CallerUser;
            var outcome = c.Status switch
            {
                CallStatus.Accepted or CallStatus.Ended => "Answered",
                CallStatus.Rejected => "Rejected",
                CallStatus.Busy => "Busy",
                _ => outgoing ? "NoAnswer" : "Missed",
            };
            return new CallLogDto(c.Id, outgoing ? "Outgoing" : "Incoming", other.Id, other.Name, c.IsVideo, outcome, c.StartedAt, c.AnsweredAt, c.EndedAt, c.DurationSec, c.EndReason, c.CallerUserId, c.CalleeUserId);
        }).ToList();
        return new CallHistoryPageDto(items, hasMore && items.Count > 0 ? items[^1].Id : null, hasMore);
    }

    // coturn "TURN REST API" credentials (use-auth-secret): username = "<expiry unix>:<userId>", credential =
    // base64(HMAC-SHA1(secret, username)). They expire by themselves and are useless without our shared secret, so a leaked
    // credential cannot turn the relay into an open proxy for long. Without TURN_SECRET only STUN is offered (works for
    // most home/office networks, not behind symmetric NAT / strict firewalls).
    public IceServersDto GetIceServers(string userId)
    {
        var expires = DateTime.UtcNow.AddSeconds(TtlSeconds);
        var servers = new List<IceServerDto>();

        var stun = Split(configuration["STUN_URLS"]);
        servers.Add(new IceServerDto(stun.Count > 0 ? stun : ["stun:stun.l.google.com:19302"], null, null));

        var turnUrls = Split(configuration["TURN_URLS"]);
        var secret = configuration["TURN_SECRET"];
        if (turnUrls.Count > 0 && !string.IsNullOrEmpty(secret))
        {
            var username = $"{new DateTimeOffset(expires).ToUnixTimeSeconds()}:{userId}";
            var credential = Convert.ToBase64String(HMACSHA1.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(username)));
            servers.Add(new IceServerDto(turnUrls, username, credential));
        }

        return new IceServersDto(servers, TtlSeconds, expires);
    }

    private static List<string> Split(string? value) =>
        (value ?? string.Empty).Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}
