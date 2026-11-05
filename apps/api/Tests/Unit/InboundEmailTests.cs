using System.Text;
using System.Text.Json;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Infrastructure.Email;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// Part G: reading received mail from Gmail / Outlook into conversations. Provider calls are faked (OAuth needs a public
// HTTPS redirect and real accounts), but the payload parsers are exercised with real-shaped Gmail / Graph resources.
public class InboundEmailTests
{
    private sealed class FakeInbox(OAuthProvider provider) : IEmailInboxClient
    {
        public OAuthProvider Provider => provider;
        public List<InboundEmail> Pending { get; } = [];
        public string NextCursor { get; set; } = "cursor-1";
        public List<string?> CursorsSeen { get; } = [];
        public List<string> TokensSeen { get; } = [];
        public Exception? SyncFails { get; set; }
        public Exception? RefreshFails { get; set; }
        public int Refreshes { get; private set; }

        public Task<EmailSyncPage> SyncAsync(string accessToken, string? cursor, int maxMessages, CancellationToken cancellationToken = default)
        {
            TokensSeen.Add(accessToken);
            CursorsSeen.Add(cursor);
            if (SyncFails is not null) throw SyncFails;
            var page = new EmailSyncPage(Pending.ToList(), NextCursor);
            Pending.Clear();
            return Task.FromResult(page);
        }

        public Task<OAuthTokenResult> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default)
        {
            Refreshes++;
            if (RefreshFails is not null) throw RefreshFails;
            return Task.FromResult(new OAuthTokenResult("fresh-token", "new-refresh", DateTime.UtcNow.AddHours(1)));
        }
    }

    private sealed class Fixture : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public User Owner { get; }
        public OAuthConnection Connection { get; }
        public FakeInbox Gmail { get; } = new(OAuthProvider.Google);
        public FakeRealtimeNotifier Notifier { get; } = new();
        public FakeFileStorageService Storage { get; } = new();
        public EmailSyncService Service { get; }

        public Fixture()
        {
            Company = Db.Add(new Company { Name = "Acme" });
            Owner = Db.Add(new User { CompanyId = Company.Id, Name = "O", Email = "o@x.test", Role = Role.Owner });
            Connection = Db.Add(new OAuthConnection
            {
                CompanyId = Company.Id, UserId = Owner.Id, Provider = OAuthProvider.Google,
                EncryptedAccessToken = "enc:old-token", EncryptedRefreshToken = "enc:refresh", ExpiresAt = DateTime.UtcNow.AddHours(1),
            });
            var events = new ChatEventPublisher(Db.Context, Storage, Notifier, NullLogger<ChatEventPublisher>.Instance);
            Service = new EmailSyncService(Db.Context, [Gmail], new FakeTokenCipher(), new InboundMediaStore(Storage, NullLogger<InboundMediaStore>.Instance), Notifier,
                new NotificationService(Db.Context, new AuditLogService(Db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance),
                new SqliteUniqueViolationDetector(), NullLogger<EmailSyncService>.Instance, events);
        }

        public static InboundEmail Mail(string id, string from = "anna@client.test", string subject = "Quote", string? text = "Hello", string? html = null,
            string? messageId = null, string? inReplyTo = null, string[]? references = null, InboundEmailAttachment[]? attachments = null, string? name = "Anna K") =>
            new(id, messageId ?? $"<{id}@client.test>", inReplyTo, references ?? [], from, name, subject, text, html, new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc).AddMinutes(id.GetHashCode() % 60 + 60), attachments ?? []);

        public void Dispose() => Db.Dispose();
    }

    // ---------------------------------------------------------------- sync service

    [Fact]
    public async Task Sync_StoresMailInTheSenderConversation_CreatesTheContact_AndAdvancesTheCursor()
    {
        using var f = new Fixture();
        f.Gmail.Pending.Add(Fixture.Mail("g1", subject: "Quote request", text: "Please send a quote"));

        var result = await f.Service.SyncCompanyAsync(f.Company.Id);

        Assert.Equal((1, 1), (result.Connections, result.NewMessages));
        var contact = Assert.Single(f.Db.Context.Contacts);
        Assert.Equal(("Anna K", "anna@client.test", NameSource.Auto), (contact.FirstName, contact.Email, contact.NameSource));
        var conversation = Assert.Single(f.Db.Context.Conversations);
        Assert.Equal((CommunicationChannel.Email, f.Connection.Id, "anna@client.test", contact.Id), (conversation.Channel, conversation.ChannelAccountId, conversation.ExternalThreadId, conversation.ContactId));
        var mail = Assert.Single(f.Db.Context.Communications);
        Assert.Equal(("Quote request", "Quote request\n\nPlease send a quote", CommunicationDirection.Inbound, "g1"), (mail.Subject, mail.Content, mail.Direction, mail.ProviderMessageId));
        Assert.Equal(mail.Id, conversation.LastMessageId);
        f.Db.Context.ChangeTracker.Clear();
        var connection = f.Db.Context.OAuthConnections.Single();
        Assert.Equal(("cursor-1", null), (connection.EmailSyncCursor, connection.EmailSyncError));
        Assert.NotNull(connection.EmailSyncedAt);
        Assert.Contains(f.Notifier.Events, e => e.Name == "MessageCreated");
        Assert.Equal(["old-token"], f.Gmail.TokensSeen);
        Assert.Equal([null], f.Gmail.CursorsSeen);

        await f.Service.SyncCompanyAsync(f.Company.Id);
        Assert.Equal("cursor-1", f.Gmail.CursorsSeen[1]); // second run continues from the stored cursor
    }

    [Fact]
    public async Task Sync_MatchesExistingContactsByAddress_IgnoringCase_AndIsIdempotent()
    {
        using var f = new Fixture();
        var existing = f.Db.Add(new Contact { CompanyId = f.Company.Id, FirstName = "Anna", Email = "Anna@Client.Test" });
        f.Gmail.Pending.Add(Fixture.Mail("g1"));
        await f.Service.SyncCompanyAsync(f.Company.Id);
        f.Gmail.Pending.Add(Fixture.Mail("g1"));    // delivered again (history overlap)
        var again = await f.Service.SyncCompanyAsync(f.Company.Id);

        Assert.Equal(0, again.NewMessages);
        Assert.Single(f.Db.Context.Contacts);
        Assert.Equal(existing.Id, f.Db.Context.Conversations.Single().ContactId);
        Assert.Single(f.Db.Context.Communications);
    }

    [Fact]
    public async Task Sync_RepliesAreLinkedByInReplyToAndReferences_WithinTheConversation()
    {
        using var f = new Fixture();
        f.Gmail.Pending.Add(Fixture.Mail("g1", messageId: "<root@client.test>"));
        f.Gmail.Pending.Add(Fixture.Mail("g2", messageId: "<second@client.test>", inReplyTo: "<root@client.test>"));
        f.Gmail.Pending.Add(Fixture.Mail("g3", messageId: "<third@client.test>", inReplyTo: "<unknown@elsewhere>", references: ["<root@client.test>", "<second@client.test>", "<unknown@elsewhere>"]));
        f.Gmail.Pending.Add(Fixture.Mail("g4", messageId: "<other@client.test>", inReplyTo: "<nope@x>"));

        await f.Service.SyncCompanyAsync(f.Company.Id);

        var mails = f.Db.Context.Communications.ToDictionary(m => m.ProviderMessageId!);
        Assert.Null(mails["g1"].ReplyToCommunicationId);
        Assert.Equal(mails["g1"].Id, mails["g2"].ReplyToCommunicationId);
        Assert.Equal(mails["g2"].Id, mails["g3"].ReplyToCommunicationId);   // newest known reference wins
        Assert.Null(mails["g4"].ReplyToCommunicationId);
        Assert.Single(f.Db.Context.Conversations);
    }

    [Fact]
    public async Task Sync_AnswersLandInTheConversationOutboundSendsUse_AdoptingTheLegacyThread()
    {
        using var f = new Fixture();
        var contact = f.Db.Add(new Contact { CompanyId = f.Company.Id, FirstName = "Anna", Email = "anna@client.test" });
        var legacy = f.Db.Add(new Conversation { CompanyId = f.Company.Id, ContactId = contact.Id, Channel = CommunicationChannel.Email, ChannelAccountId = "legacy", ExternalThreadId = "anna@client.test" });
        f.Gmail.Pending.Add(Fixture.Mail("g1"));

        await f.Service.SyncCompanyAsync(f.Company.Id);

        Assert.Single(f.Db.Context.Conversations);
        Assert.Equal(legacy.Id, f.Db.Context.Communications.Single().ConversationId);
    }

    [Fact]
    public async Task Sync_HtmlIsSanitized_PlainTextDerivedWhenMissing_AttachmentsStored_InlineSkipped()
    {
        using var f = new Fixture();
        const string html = "<p>Hi <b>Anna</b></p><script>alert(1)</script><img src=\"https://tracker.test/p.gif\"><a href=\"javascript:evil()\" onclick=\"x()\">bad</a><a href=\"https://ok.test\">ok</a><iframe src=\"https://x\"></iframe>";
        f.Gmail.Pending.Add(Fixture.Mail("g1", text: null, html: html, attachments:
        [
            new InboundEmailAttachment("offer.pdf", "application/pdf", [1, 2, 3], false),
            new InboundEmailAttachment("logo.png", "image/png", [9], true),
        ]));

        await f.Service.SyncCompanyAsync(f.Company.Id);

        var mail = f.Db.Context.Communications.Single();
        Assert.DoesNotContain("<script", mail.HtmlBody);
        Assert.DoesNotContain("onclick", mail.HtmlBody);
        Assert.DoesNotContain("javascript:", mail.HtmlBody);
        Assert.DoesNotContain("<iframe", mail.HtmlBody);
        Assert.DoesNotContain("tracker.test", mail.HtmlBody);
        Assert.Contains("<b>Anna</b>", mail.HtmlBody);
        Assert.Contains("rel=\"noopener noreferrer nofollow\"", mail.HtmlBody);
        Assert.Contains("Hi Anna", mail.Content);
        var file = Assert.Single(f.Db.Context.MessageAttachments);
        Assert.Equal(("offer.pdf", MessageAttachmentType.File), (file.FileName, file.Type));
        Assert.Single(f.Storage.Uploaded);
    }

    [Fact]
    public async Task Sync_ExpiringTokenIsRefreshed_AndStored_RevokedTokenSaysReconnect()
    {
        using var f = new Fixture();
        f.Connection.ExpiresAt = DateTime.UtcNow.AddMinutes(1);
        f.Db.Context.SaveChanges();
        f.Gmail.Pending.Add(Fixture.Mail("g1"));

        await f.Service.SyncCompanyAsync(f.Company.Id);

        Assert.Equal(1, f.Gmail.Refreshes);
        Assert.Equal(["fresh-token"], f.Gmail.TokensSeen);
        f.Db.Context.ChangeTracker.Clear();
        var stored = f.Db.Context.OAuthConnections.Single();
        Assert.Equal(("enc:fresh-token", "enc:new-refresh"), (stored.EncryptedAccessToken, stored.EncryptedRefreshToken));

        stored.ExpiresAt = DateTime.UtcNow.AddMinutes(1);
        f.Db.Context.SaveChanges();
        f.Gmail.RefreshFails = new ExternalServiceException("revoked") { ProviderStatusCode = 401 };
        var result = await f.Service.SyncCompanyAsync(f.Company.Id);

        Assert.Equal(0, result.NewMessages);
        Assert.Equal("reconnect_required", Assert.Single(result.Statuses).Error);
    }

    [Fact]
    public async Task Sync_TransientProviderErrors_AreRecordedNotThrown_AndRetriedFromTheSameCursor()
    {
        using var f = new Fixture();
        f.Connection.EmailSyncCursor = "c-old";
        f.Db.Context.SaveChanges();
        f.Gmail.SyncFails = new ExternalServiceException("slow") { IsTimeout = true };

        var failed = await f.Service.SyncCompanyAsync(f.Company.Id);
        f.Gmail.SyncFails = null;
        f.Gmail.Pending.Add(Fixture.Mail("g1"));
        var ok = await f.Service.SyncCompanyAsync(f.Company.Id);

        Assert.Equal("provider_unavailable", Assert.Single(failed.Statuses).Error);
        Assert.Equal(["c-old", "c-old"], f.Gmail.CursorsSeen);
        Assert.Equal((1, null), (ok.NewMessages, Assert.Single(ok.Statuses).Error));
    }

    [Fact]
    public async Task Sync_OtherCompaniesMailboxesAreNeverTouched()
    {
        using var f = new Fixture();
        var other = f.Db.Add(new Company { Name = "Other" });
        var otherUser = f.Db.Add(new User { CompanyId = other.Id, Name = "X", Email = "x@x.test" });
        f.Db.Add(new OAuthConnection { CompanyId = other.Id, UserId = otherUser.Id, Provider = OAuthProvider.Google, EncryptedAccessToken = "enc:other", ExpiresAt = DateTime.UtcNow.AddHours(1) });
        f.Gmail.Pending.Add(Fixture.Mail("g1"));

        var result = await f.Service.SyncCompanyAsync(f.Company.Id);

        Assert.Equal(1, result.Connections);
        Assert.Equal(["old-token"], f.Gmail.TokensSeen);
        Assert.All(f.Db.Context.Communications.IgnoreQueryFilters(), m => Assert.Equal(f.Company.Id, m.CompanyId));
    }

    // ---------------------------------------------------------------- payload parsers

    private static string B64Url(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    [Fact]
    public async Task GmailParser_ReadsHeaders_MultipartBodies_AndAttachments()
    {
        var json = """
            {"id":"18c1","labelIds":["INBOX","UNREAD"],"internalDate":"1767261600000","payload":{
              "mimeType":"multipart/mixed","headers":[
                {"name":"From","value":"\"Anna K\" <Anna@Client.test>"},{"name":"Subject","value":"Quote"},
                {"name":"Message-ID","value":"<abc@mail.gmail.com>"},{"name":"In-Reply-To","value":"<prev@x>"},
                {"name":"References","value":"<a@x> <prev@x>"}],
              "parts":[
                {"mimeType":"multipart/alternative","parts":[
                  {"mimeType":"text/plain","filename":"","body":{"size":5,"data":"@PLAIN@"}},
                  {"mimeType":"text/html","filename":"","body":{"size":9,"data":"@HTML@"}}]},
                {"mimeType":"application/pdf","filename":"offer.pdf","headers":[{"name":"Content-Disposition","value":"attachment; filename=offer.pdf"}],"body":{"size":3,"attachmentId":"att-1"}}]}}
            """.Replace("@PLAIN@", B64Url("Plain")).Replace("@HTML@", B64Url("<b>Html</b>"));
        var fetched = new List<(string, string)>();

        var mail = await GmailInboxClient.ParseAsync(JsonDocument.Parse(json).RootElement, (m, a) => { fetched.Add((m, a)); return Task.FromResult(new byte[] { 1, 2, 3 }); });

        Assert.NotNull(mail);
        Assert.Equal(("18c1", "anna@client.test", "Anna K", "Quote"), (mail.ProviderMessageId, mail.FromEmail, mail.FromName, mail.Subject));
        Assert.Equal(("<abc@mail.gmail.com>", "<prev@x>"), (mail.InternetMessageId, mail.InReplyTo));
        Assert.Equal(["<a@x>", "<prev@x>"], mail.References);
        Assert.Equal(("Plain", "<b>Html</b>"), (mail.TextBody, mail.HtmlBody));
        var attachment = Assert.Single(mail.Attachments);
        Assert.Equal(("offer.pdf", "application/pdf", false), (attachment.FileName, attachment.MimeType, attachment.IsInline));
        Assert.Equal([("18c1", "att-1")], fetched);
        Assert.Equal(new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc), mail.ReceivedAt);
    }

    [Fact]
    public async Task GmailParser_SkipsMailWeSentAndMessagesWithoutAValidSender()
    {
        var sent = """{"id":"1","labelIds":["SENT"],"payload":{"headers":[{"name":"From","value":"me@x.test"}]}}""";
        var noSender = """{"id":"2","labelIds":["INBOX"],"payload":{"headers":[{"name":"From","value":"garbage"}]}}""";

        Assert.Null(await GmailInboxClient.ParseAsync(JsonDocument.Parse(sent).RootElement, (_, _) => Task.FromResult(Array.Empty<byte>())));
        Assert.Null(await GmailInboxClient.ParseAsync(JsonDocument.Parse(noSender).RootElement, (_, _) => Task.FromResult(Array.Empty<byte>())));
    }

    [Fact]
    public void OutlookParser_ReadsGraphMessage_HtmlBody_RfcHeaders()
    {
        const string json = """
            {"id":"AAMk1","internetMessageId":"<g1@outlook.com>","subject":"Hello","receivedDateTime":"2026-01-01T10:00:00Z","isDraft":false,
             "from":{"emailAddress":{"name":"Bob","address":"Bob@Corp.test"}},
             "body":{"contentType":"html","content":"<p>Hi</p>"},
             "internetMessageHeaders":[{"name":"In-Reply-To","value":"<x@y>"},{"name":"References","value":"<w@y> <x@y>"}]}
            """;

        var mail = OutlookInboxClient.Parse(JsonDocument.Parse(json).RootElement, []);

        Assert.NotNull(mail);
        Assert.Equal(("AAMk1", "bob@corp.test", "Bob", "Hello", "<g1@outlook.com>"), (mail.ProviderMessageId, mail.FromEmail, mail.FromName, mail.Subject, mail.InternetMessageId));
        Assert.Equal(("<p>Hi</p>", null, "<x@y>"), (mail.HtmlBody, mail.TextBody, mail.InReplyTo));
        Assert.Equal(["<w@y>", "<x@y>"], mail.References);
        Assert.Equal(new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc), mail.ReceivedAt);
    }

    [Theory]
    [InlineData("\"Anna K\" <Anna@Client.test>", "Anna K", "anna@client.test")]
    [InlineData("<a@b.c>", null, "a@b.c")]
    [InlineData("a@b.c", null, "a@b.c")]
    [InlineData("not an address", null, null)]
    [InlineData(null, null, null)]
    public void EmailAddressParser_HandlesCommonShapes(string? header, string? name, string? email) =>
        Assert.Equal((name, email), EmailAddressParser.Parse(header));

    [Fact]
    public void Sanitizer_PlainTextKeepsLineBreaksAndDecodesEntities()
    {
        var text = EmailBodySanitizer.ToPlainText("<div>Hello&nbsp;Anna</div><p>Line&amp;two<br>three</p>");

        Assert.Contains("Hello", text);
        Assert.Contains("Line&two", text);
        Assert.Contains("\n", text);
    }
}
