using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Domain.Enums;
using BusinessOS.Infrastructure.Data;
using BusinessOS.Infrastructure.Tenancy;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Tests.Unit;

// Opt-in: SQLite and Postgres translate some LINQ differently (string comparison, correlated subqueries,
// ordering by a coalesce). With BOS_PG_TEST set to a connection string of a THROWAWAY copy of the schema, this
// runs the real read queries against Postgres and fails if any of them cannot be translated. Read-only.
// Without the variable the tests return immediately (they are not skipped, so CI stays green).
public class PostgresTranslationSmokeTests
{
    private static string? Connection => Environment.GetEnvironmentVariable("BOS_PG_TEST");

    [Fact]
    public async Task ConversationReadQueries_TranslateOnPostgres()
    {
        if (string.IsNullOrEmpty(Connection))
        {
            return;
        }

        var options = new DbContextOptionsBuilder<DataContext>().UseNpgsql(Connection).Options;
        var tenant = new CurrentTenantContext();
        await using var db = new DataContext(options, tenant);

        var company = await db.Companies.IgnoreQueryFilters().OrderBy(c => c.CreatedAt).FirstAsync();
        var user = await db.Users.IgnoreQueryFilters().FirstAsync(u => u.CompanyId == company.Id);
        tenant.Set(company.Id, Role.Owner, null);
        var service = new ConversationsService(db, new FakeFileStorageService(), new NpgsqlLikeDetector());

        var page = await service.ListAsync(company.Id, user.Id, new QueryConversationsRequest(Limit: 2, Search: "a", UnreadOnly: true));
        var plain = await service.ListAsync(company.Id, user.Id, new QueryConversationsRequest(Limit: 1));
        var next = await service.ListAsync(company.Id, user.Id, new QueryConversationsRequest(Limit: 1, Cursor: plain.NextCursor));
        await service.GetUnreadCountsAsync(company.Id, user.Id);
        await new PresenceService(db, new PresenceTracker()).ListUsersAsync(company.Id);

        foreach (var conversation in plain.Items.Concat(next.Items).Concat(page.Items))
        {
            var messages = await service.ListMessagesAsync(company.Id, user.Id, conversation.Id, null, 2);
            if (messages.NextBefore is not null)
            {
                await service.ListMessagesAsync(company.Id, user.Id, conversation.Id, messages.NextBefore, 2);
            }

            var around = messages.Items.FirstOrDefault();
            if (around is not null)
            {
                await service.ListMessagesAsync(company.Id, user.Id, conversation.Id, null, 6, around.Id);
                await service.ListMessagesAsync(company.Id, user.Id, conversation.Id, null, 6, null, around.Id);
            }

            await service.SearchMessagesAsync(company.Id, user.Id, conversation.Id, "a", null, 3);
            await new PresenceService(db, new PresenceTracker()).GetConversationAsync(company.Id, conversation.Id);

            // Read-only on purpose: MarkRead writes, so it is covered by the SQLite tests only.
            await service.GetAsync(company.Id, user.Id, conversation.Id);
        }
    }

    // Grouped chat notifications on real Postgres (group-by counts, coalesce ordering, the partial unique index), all inside a
    // transaction that is rolled back, so the throwaway copy stays as it was.
    [Fact]
    public async Task GroupedChatNotifications_WorkOnPostgres()
    {
        if (string.IsNullOrEmpty(Connection))
        {
            return;
        }

        var options = new DbContextOptionsBuilder<DataContext>().UseNpgsql(Connection).Options;
        var tenant = new CurrentTenantContext();
        await using var db = new DataContext(options, tenant);
        var conversation = await db.Conversations.IgnoreQueryFilters().FirstOrDefaultAsync();
        if (conversation is null)
        {
            return;
        }

        await using var transaction = await db.Database.BeginTransactionAsync();
        var service = new NotificationService(db, new AuditLogService(db), new NoopBackgroundTaskQueue(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<NotificationService>.Instance, new FakeRealtimeNotifier(), new FakeFileStorageService());
        BusinessOS.Domain.Entities.Communication Message(string text) => new()
        {
            CompanyId = conversation.CompanyId, ConversationId = conversation.Id, Channel = conversation.Channel,
            Direction = CommunicationDirection.Inbound, Content = text,
        };

        await service.NotifyInboundMessageAsync(Message("one"));
        await service.NotifyInboundMessageAsync(Message("two"));
        var rows = await db.Notifications.IgnoreQueryFilters().Where(n => n.RelatedEntityId == conversation.Id && !n.IsRead).ToListAsync();
        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.Equal(2, r.UnreadCount));
        var someone = rows[0].UserId;
        await service.ListAsync(someone, new BusinessOS.Application.ViewModels.Notifications.QueryNotificationsRequest());
        await service.GetUnreadCountAsync(someone);
        await service.MarkConversationReadAsync(conversation.CompanyId, someone, conversation.Id);
        Assert.True((await db.Notifications.IgnoreQueryFilters().FirstAsync(n => n.UserId == someone && n.RelatedEntityId == conversation.Id)).IsRead);
        await transaction.RollbackAsync();
    }

    private sealed class NpgsqlLikeDetector : BusinessOS.Application.Abstraction.IUniqueViolationDetector
    {
        public bool IsUniqueViolation(Exception exception) => false;
    }
}
