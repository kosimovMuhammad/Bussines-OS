using BusinessOS.Application.Services;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Infrastructure.Migrations;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

public class TelegramChatLinkPerBotTests
{
    [Fact]
    public void SameChatOnTwoBots_IsTwoLinks_ButTheSameChatOnOneBotIsUnique()
    {
        using var db = new TestDb();
        var company = db.Add(new Company { Name = "Acme" });
        db.Add(new TelegramChatLink { CompanyId = company.Id, TelegramAccountId = "bot-1", ChatId = 5, TelegramUserId = 5 });
        db.Add(new TelegramChatLink { CompanyId = company.Id, TelegramAccountId = "bot-2", ChatId = 5, TelegramUserId = 5 });

        var duplicate = new TelegramChatLink { CompanyId = company.Id, TelegramAccountId = "bot-1", ChatId = 5, TelegramUserId = 5 };
        db.Context.TelegramChatLinks.Add(duplicate);

        Assert.Throws<DbUpdateException>(() => db.Context.SaveChanges());
    }

    [Fact]
    public void Backfill_UsesTheConversationsBot_ElseTheOldestBot_ElseStaysLegacy_AndIsIdempotent()
    {
        using var db = new TestDb();
        var company = db.Add(new Company { Name = "Acme" });
        var lonely = db.Add(new Company { Name = "NoBots" });
        var oldBot = db.Add(new TelegramAccount { CompanyId = company.Id, BotUsername = "old", EncryptedBotToken = "x", CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
        var newBot = db.Add(new TelegramAccount { CompanyId = company.Id, BotUsername = "new", EncryptedBotToken = "x", CreatedAt = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc) });
        var conversation = db.Add(new Conversation { CompanyId = company.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = newBot.Id, ExternalThreadId = "1" });
        var viaConversation = db.Add(new TelegramChatLink { CompanyId = company.Id, ChatId = 1, TelegramUserId = 1, ConversationId = conversation.Id });
        var viaOldest = db.Add(new TelegramChatLink { CompanyId = company.Id, ChatId = 2, TelegramUserId = 2 });
        var noBots = db.Add(new TelegramChatLink { CompanyId = lonely.Id, ChatId = 3, TelegramUserId = 3 });

        for (var run = 0; run < 2; run++)
        {
            db.Context.Database.ExecuteSqlRaw(TelegramChatLinkBackfillSql.Statement);
            db.Context.ChangeTracker.Clear();
        }

        string AccountOf(string id) => db.Context.TelegramChatLinks.IgnoreQueryFilters().Single(l => l.Id == id).TelegramAccountId;
        Assert.Equal(newBot.Id, AccountOf(viaConversation.Id));
        Assert.Equal(oldBot.Id, AccountOf(viaOldest.Id));
        Assert.Equal("legacy", AccountOf(noBots.Id));
    }

    [Fact]
    public async Task Webhook_SameUserOnTwoBots_CreatesTwoLinks_AndEachBotKeepsItsOwnConversation()
    {
        using var db = new TestDb();
        var company = db.Add(new Company { Name = "Acme" });
        var bot1 = db.Add(new TelegramAccount { CompanyId = company.Id, BotUsername = "b1", EncryptedBotToken = "x" });
        var bot2 = db.Add(new TelegramAccount { CompanyId = company.Id, BotUsername = "b2", EncryptedBotToken = "x" });
        var service = new TelegramService(
            db.Context, new FakeTelegramApiClient(), new FakeTokenCipher(), new ConfigurationBuilder().Build(), new FakeRealtimeNotifier(),
            new NotificationService(db.Context, new AuditLogService(db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance),
            NullLogger<TelegramService>.Instance, new SqliteUniqueViolationDetector());

        await service.ProcessWebhookAsync(bot1.WebhookSecret, Update(1));
        await service.ProcessWebhookAsync(bot2.WebhookSecret, Update(2));
        await service.ProcessWebhookAsync(bot1.WebhookSecret, Update(3));

        var links = db.Context.TelegramChatLinks.OrderBy(l => l.CreatedAt).ToList();
        Assert.Equal(2, links.Count);
        Assert.Equal(new[] { bot1.Id, bot2.Id }.OrderBy(x => x), links.Select(l => l.TelegramAccountId).OrderBy(x => x));
        Assert.Equal(2, db.Context.Conversations.Count());
    }

    private static string Update(int id) =>
        "{\"update_id\":" + id + ",\"message\":{\"message_id\":" + id + ",\"date\":1700000000,\"chat\":{\"id\":555,\"type\":\"private\"},\"from\":{\"id\":9,\"first_name\":\"Ann\"},\"text\":\"hi " + id + "\"}}";
}
