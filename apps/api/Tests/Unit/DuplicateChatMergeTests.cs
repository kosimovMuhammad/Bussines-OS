using BusinessOS.Application.Services;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Tests.Unit;

// One person = one chat: a placeholder thread ('legacy:{contactId}') of a contact who also has the real Telegram chat
// on the same bot is folded into that chat, both by the startup repair and right after a chat is linked to the contact.
public class DuplicateChatMergeTests
{
    private sealed class Fixture : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public TelegramAccount Bot { get; }
        public Contact Muhammad { get; }
        public ConversationsService Conversations { get; }
        public ConversationMergeService Merger { get; }

        public Fixture()
        {
            Company = Db.Add(new Company { Name = "Acme" });
            Bot = Db.Add(new TelegramAccount { CompanyId = Company.Id, BotUsername = "b", EncryptedBotToken = "enc:t" });
            Muhammad = Db.Add(new Contact { CompanyId = Company.Id, FirstName = "Muhammad" });
            var storage = new FakeFileStorageService();
            Conversations = new ConversationsService(Db.Context, storage, new SqliteUniqueViolationDetector());
            Merger = new ConversationMergeService(Db.Context, Conversations, storage);
            Db.TenantContext.Set(Company.Id, Role.Owner, null, "owner");
        }

        public Conversation Chat(string thread, string? contactId, params string[] texts)
        {
            var c = Db.Add(new Conversation { CompanyId = Company.Id, ContactId = contactId, Channel = CommunicationChannel.Telegram, ChannelAccountId = Bot.Id, ExternalThreadId = thread });
            var minute = 0;
            foreach (var text in texts)
            {
                Db.Add(new Communication
                {
                    CompanyId = Company.Id, ContactId = contactId, ConversationId = c.Id, Channel = CommunicationChannel.Telegram,
                    Direction = CommunicationDirection.Outbound, Content = text, Timestamp = new DateTime(2026, 11, 7, 10, minute++, 0, DateTimeKind.Utc),
                });
            }

            return c;
        }

        public (bool Archived, int Messages) State(string conversationId)
        {
            Db.Context.ChangeTracker.Clear();
            var c = Db.Context.Conversations.IgnoreQueryFilters().Single(x => x.Id == conversationId);
            return (c.IsArchived, Db.Context.Communications.IgnoreQueryFilters().Count(m => m.ConversationId == conversationId));
        }

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task Repair_FoldsTheContactsPlaceholderIntoItsRealChat_Once()
    {
        using var f = new Fixture();
        var real = f.Chat("8095703826", f.Muhammad.Id, "hi", "voice");
        f.Db.Add(new TelegramChatLink { CompanyId = f.Company.Id, ContactId = f.Muhammad.Id, TelegramAccountId = f.Bot.Id, ChatId = 8095703826, TelegramUserId = 8095703826, ConversationId = real.Id });
        var placeholder = f.Chat("legacy:" + f.Muhammad.Id, f.Muhammad.Id, "q", "salom");
        var repair = new ConversationLinkRepair(f.Db.Context, f.Merger);

        var first = await repair.RunAsync();
        var second = await repair.RunAsync();

        Assert.Equal(1, first.Merged);
        Assert.Equal(0, second.Merged);
        Assert.Equal((false, 4), f.State(real.Id));
        Assert.Equal((true, 0), f.State(placeholder.Id)); // emptied and hidden from the inbox
    }

    [Fact]
    public async Task Repair_DoesNotMergeAcrossDifferentContacts()
    {
        using var f = new Fixture();
        var other = f.Db.Add(new Contact { CompanyId = f.Company.Id, FirstName = "Other" });
        var real = f.Chat("222", other.Id, "hi");
        f.Db.Add(new TelegramChatLink { CompanyId = f.Company.Id, ContactId = f.Muhammad.Id, TelegramAccountId = f.Bot.Id, ChatId = 222, TelegramUserId = 222, ConversationId = real.Id });
        var placeholder = f.Chat("legacy:" + f.Muhammad.Id, f.Muhammad.Id, "q");

        var result = await new ConversationLinkRepair(f.Db.Context, f.Merger).RunAsync();

        Assert.Equal(0, result.Merged);
        Assert.Equal((false, 1), f.State(placeholder.Id));
    }

    [Fact]
    public async Task LinkingAChatToAContact_FoldsThatContactsPlaceholderIntoIt()
    {
        using var f = new Fixture();
        var placeholder = f.Chat("legacy:" + f.Muhammad.Id, f.Muhammad.Id, "q", "salom");
        var real = f.Chat("8095703826", null, "hi");
        var contacts = new ContactsService(f.Db.Context, null!, new NoopLimitEnforcementService(), null!);
        var linker = new ConversationContactLinker(f.Db.Context, f.Conversations, contacts, new FakeFileStorageService(), merger: f.Merger);

        await linker.LinkAsync(f.Company.Id, "owner", real.Id, f.Muhammad.Id);

        Assert.Equal((false, 3), f.State(real.Id));
        Assert.Equal((true, 0), f.State(placeholder.Id));
    }
}
