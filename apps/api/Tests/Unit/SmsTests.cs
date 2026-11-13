using System.Net;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Infrastructure.Sms;
using BusinessOS.Tests.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

public class SmsTests
{
    private sealed class FakeSmsClient : ISmsProviderClient
    {
        public SmsProviderType Provider => SmsProviderType.SmsTo;
        public List<(IReadOnlyDictionary<string, string> Credentials, string Sender, string To, string Text, string? Callback)> Sent { get; } = [];
        public Exception? Fail { get; set; }
        private int counter;

        public Task<SmsSendResult> SendAsync(IReadOnlyDictionary<string, string> credentials, string senderId, string to, string text, string? callbackUrl, CancellationToken cancellationToken = default)
        {
            Sent.Add((credentials, senderId, to, text, callbackUrl));
            return Fail is not null ? throw Fail : Task.FromResult(new SmsSendResult("sms-" + ++counter));
        }
    }

    private sealed class Fixture : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public User Owner { get; }
        public Contact Anna { get; }
        public FakeSmsClient Client { get; } = new();
        public FakeRealtimeNotifier Notifier { get; } = new();
        public SmsService Sms { get; }
        public MessageActionsService Actions { get; }
        public ConversationsService Conversations { get; }
        public ChatActor Actor => new(Company.Id, Owner.Id, Role.Owner);

        public Fixture(string? phone = "+992 90 000 0001")
        {
            Company = Db.Add(new Company { Name = "Acme" });
            Owner = Db.Add(new User { CompanyId = Company.Id, Name = "O", Email = "o@x.test", Role = Role.Owner });
            Anna = Db.Add(new Contact { CompanyId = Company.Id, FirstName = "Anna", Phone = phone });
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["PUBLIC_URL"] = "https://crm.test/" }).Build();
            var events = new ChatEventPublisher(Db.Context, new FakeFileStorageService(), Notifier, NullLogger<ChatEventPublisher>.Instance);
            Sms = new SmsService(Db.Context, new FakeTokenCipher(), new AuditLogService(Db.Context), config, NullLogger<SmsService>.Instance, events);
            var storage = new FakeFileStorageService();
            var transcoder = new FakeAudioTranscoder();
            var gateway = new ChannelGateway(Db.Context, new FakeTelegramApiClient(), new FakeWhatsAppClient(), new FakeInstagramApiClient(), new FakeGmailClient(), new FakeOutlookClient(),
                new FakeTokenCipher(), storage, transcoder, [Client], config);
            Actions = new MessageActionsService(Db.Context, gateway, storage, new MessageAttachmentService(Db.Context, storage, transcoder), Notifier, new AuditLogService(Db.Context), NullLogger<MessageActionsService>.Instance);
            Conversations = new ConversationsService(Db.Context, storage, new SqliteUniqueViolationDetector());
            Db.TenantContext.Set(Company.Id, Role.Owner, null);
        }

        public Task<SmsAccountDto> Connect() =>
            Sms.ConnectAsync(Company.Id, Owner.Id, new ConnectSmsAccountRequest("SmsTo", "ACME", new Dictionary<string, string> { ["apiKey"] = "secret-key", ["junk"] = "ignored" }));

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task Connect_StoresCredentialsEncrypted_KeepsOnlyKnownKeys_AndNeverReturnsThem()
    {
        using var f = new Fixture();

        var dto = await f.Connect();

        var stored = f.Db.Context.SmsAccounts.Single();
        Assert.StartsWith("enc:", stored.EncryptedCredentials);   // FakeTokenCipher marks encrypted values
        Assert.DoesNotContain("junk", stored.EncryptedCredentials);
        Assert.Equal($"https://crm.test/webhooks/sms/{stored.WebhookSecret}", dto.CallbackUrl);
        Assert.DoesNotContain("secret-key", System.Text.Json.JsonSerializer.Serialize(dto));
        await Assert.ThrowsAsync<CodedAppException>(() => f.Sms.ConnectAsync(f.Company.Id, f.Owner.Id, new ConnectSmsAccountRequest("OsonSms", "ACME", new Dictionary<string, string> { ["login"] = "x" })));
        Assert.Equal(["OsonSms", "SmsTo"], f.Sms.ListProviders().Select(p => p.Id));
    }

    [Theory]
    [InlineData("+992 90 000 0001", "992900000001")]
    [InlineData("00992900000001", "992900000001")]
    [InlineData("900000001", "992900000001")]
    [InlineData("992 00 900000001", "992900000001")]
    [InlineData("+7 912 345 67 89", "79123456789")]
    public void SmsPhone_NormalizesTajikAndInternationalNumbers(string raw, string expected) =>
        Assert.Equal(expected, SmsPhone.Normalize(raw));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("99290000")]
    public void SmsPhone_RejectsNumbersThatCannotReceiveSms(string? raw) =>
        Assert.Equal("invalid_sms_number", Assert.Throws<CodedAppException>(() => SmsPhone.Normalize(raw)).Code);

    [Fact]
    public async Task OpenConversation_ThenSend_GoesThroughTheGateway_WithCallbackUrl_AndTajikNumber()
    {
        using var f = new Fixture();
        var account = await f.Connect();

        var conversation = await f.Conversations.OpenAsync(f.Company.Id, f.Owner.Id, new OpenConversationRequest(f.Anna.Id, CommunicationChannel.Sms));
        var again = await f.Conversations.OpenAsync(f.Company.Id, f.Owner.Id, new OpenConversationRequest(f.Anna.Id, CommunicationChannel.Sms));
        var sent = await f.Actions.SendAsync(f.Actor, conversation.Id, new SendMessageRequest(Text: "Your order is ready"));

        Assert.Equal(conversation.Id, again.Id);
        Assert.Equal(account.Id, conversation.ChannelAccountId);
        var call = Assert.Single(f.Client.Sent);
        Assert.Equal(("ACME", "992900000001", "Your order is ready"), (call.Sender, call.To, call.Text));
        Assert.Equal("secret-key", call.Credentials["apiKey"]);
        Assert.StartsWith("https://crm.test/webhooks/sms/", call.Callback);
        Assert.Equal(("Sent", "Sms"), (sent.Status, sent.Channel));
        Assert.Equal("sms-1", f.Db.Context.Communications.Single().ProviderMessageId);
    }

    [Fact]
    public async Task Send_Failures_AreClassified_LongTextAndAttachmentsRefused()
    {
        using var f = new Fixture();
        await f.Connect();
        var conversation = await f.Conversations.OpenAsync(f.Company.Id, f.Owner.Id, new OpenConversationRequest(f.Anna.Id, CommunicationChannel.Sms));

        f.Client.Fail = new ExternalServiceException("bad key") { ProviderStatusCode = 401 };
        await Assert.ThrowsAsync<ProviderUnauthorizedException>(() => f.Actions.SendAsync(f.Actor, conversation.Id, new SendMessageRequest(Text: "x")));
        f.Client.Fail = new ExternalServiceException("slow") { IsTimeout = true };
        await Assert.ThrowsAsync<ServiceUnavailableException>(() => f.Actions.SendAsync(f.Actor, conversation.Id, new SendMessageRequest(Text: "x")));
        f.Client.Fail = null;
        var tooLong = await Assert.ThrowsAsync<CodedAppException>(() => f.Actions.SendAsync(f.Actor, conversation.Id, new SendMessageRequest(Text: new string('x', 1001))));
        var noReply = await Assert.ThrowsAsync<ChannelFeatureNotSupportedException>(() => f.Actions.SendAsync(f.Actor, conversation.Id, new SendMessageRequest(Text: "x", ReplyToMessageId: "m")));

        Assert.Equal("sms_too_long", tooLong.Code);
        Assert.Equal("channel_feature_not_supported", noReply.Code);
        Assert.Equal(3, f.Db.Context.Communications.Count(m => m.Status == CommunicationStatus.Failed)); // 401, timeout, too long
    }

    [Fact]
    public async Task Open_NeedsAGateway_ANumber_AndTelegramInstagramNeedTheCustomerToWriteFirst()
    {
        using var f = new Fixture();
        var noGateway = await Assert.ThrowsAsync<CodedAppException>(() => f.Conversations.OpenAsync(f.Company.Id, f.Owner.Id, new OpenConversationRequest(f.Anna.Id, CommunicationChannel.Sms)));
        var must = await Assert.ThrowsAsync<CodedAppException>(() => f.Conversations.OpenAsync(f.Company.Id, f.Owner.Id, new OpenConversationRequest(f.Anna.Id, CommunicationChannel.Telegram)));
        var note = await f.Conversations.OpenAsync(f.Company.Id, f.Owner.Id, new OpenConversationRequest(f.Anna.Id, CommunicationChannel.ManualNote));

        Assert.Equal(("no_sms_account", "customer_must_message_first"), (noGateway.Code, must.Code));
        Assert.Equal("ManualNote", note.Channel);

        using var other = new Fixture(phone: null);
        await other.Connect();
        await Assert.ThrowsAsync<CodedAppException>(() => other.Conversations.OpenAsync(other.Company.Id, other.Owner.Id, new OpenConversationRequest(other.Anna.Id, CommunicationChannel.Sms)));
    }

    [Fact]
    public async Task DeliveryReport_UpdatesStatusForward_OnlyForTheOwningAccount()
    {
        using var f = new Fixture();
        var account = await f.Connect();
        var conversation = await f.Conversations.OpenAsync(f.Company.Id, f.Owner.Id, new OpenConversationRequest(f.Anna.Id, CommunicationChannel.Sms));
        await f.Actions.SendAsync(f.Actor, conversation.Id, new SendMessageRequest(Text: "hi"));
        var secret = f.Db.Context.SmsAccounts.Single().WebhookSecret;

        await f.Sms.ProcessCallbackAsync("wrong-secret", """{"message_id":"sms-1","status":"DELIVERED"}""");
        Assert.Equal(CommunicationStatus.Sent, f.Db.Context.Communications.Single().Status);

        await f.Sms.ProcessCallbackAsync(secret, """{"message_id":"sms-1","status":"DELIVERED"}""");
        f.Db.Context.ChangeTracker.Clear();
        var delivered = f.Db.Context.Communications.Single();
        Assert.Equal(CommunicationStatus.Delivered, delivered.Status);
        Assert.NotNull(delivered.DeliveredAt);

        await f.Sms.ProcessCallbackAsync(secret, """{"message_id":"sms-1","status":"FAILED"}"""); // late failure must not undo delivery
        f.Db.Context.ChangeTracker.Clear();
        Assert.Equal(CommunicationStatus.Delivered, f.Db.Context.Communications.Single().Status);
        Assert.Contains(f.Notifier.Events, e => e.Name == "MessageUpdated");
        Assert.NotNull(account.Id);
    }

    [Theory]
    [InlineData("""{"message_id":"a","status":"delivered"}""", "a", CommunicationStatus.Delivered)]
    [InlineData("""[{"id":7,"state":"UNDELIVERED"}]""", "7", CommunicationStatus.Failed)]
    [InlineData("""{"msg_id":"b","dlr_status":"rejected"}""", "b", CommunicationStatus.Failed)]
    [InlineData("""{"id":"c"}""", "c", null)]
    [InlineData("not json", null, null)]
    public void ParseReport_IsTolerantAboutKeyNamesAndGarbage(string json, string? id, CommunicationStatus? status) =>
        Assert.Equal((id, status), SmsService.ParseReport(json));

    [Fact]
    public async Task OsonSmsClient_SendsTheDocumentedGetRequest_WithBearerAndHash_AndReadsTheIdOrError()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, """{"msg_id":"123","txn_id":"x"}""");
        var client = new OsonSmsClient(new StubFactory(handler), new ConfigurationBuilder().Build(), NullLogger<OsonSmsClient>.Instance);
        var creds = new Dictionary<string, string> { ["login"] = "shop", ["token"] = "tkn", ["hashSecret"] = "s3" };

        var result = await client.SendAsync(creds, "SHOP", "992900000001", "Салом", null);

        Assert.Equal("123", result.MessageId);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("Bearer tkn", request.Headers.Authorization!.ToString());
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
        Assert.Equal(("shop", "SHOP", "992900000001", "Салом"), (query["login"], query["from"], query["phone_number"], query["msg"]));
        Assert.Equal(OsonSmsClient.Hash(query["txn_id"]!, "shop", "SHOP", "992900000001", "s3"), query["str_hash"]);
        Assert.Equal(64, query["str_hash"]!.Length);

        var failing = new OsonSmsClient(new StubFactory(new RecordingHandler(HttpStatusCode.OK, """{"error":{"code":5,"msg":"Low balance","error_type":"x"}}""")), new ConfigurationBuilder().Build(), NullLogger<OsonSmsClient>.Instance);
        var ex = await Assert.ThrowsAsync<ExternalServiceException>(() => failing.SendAsync(creds, "SHOP", "992900000001", "x", null));
        Assert.Equal("Low balance", ex.Message);
    }

    [Fact]
    public async Task SmsToClient_PostsJsonWithBearerAndCallback_AndMapsHttpErrors()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, """{"success":true,"message_id":"m-9"}""");
        var client = new SmsToClient(new StubFactory(handler), NullLogger<SmsToClient>.Instance);

        var result = await client.SendAsync(new Dictionary<string, string> { ["apiKey"] = "k" }, "ACME", "992900000001", "hello", "https://crm.test/webhooks/sms/abc");

        Assert.Equal("m-9", result.MessageId);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://api.sms.to/sms/send", request.RequestUri!.ToString());
        Assert.Equal("Bearer k", request.Headers.Authorization!.ToString());
        var body = System.Text.Json.JsonDocument.Parse(handler.Bodies[0]).RootElement;
        Assert.Equal(("+992900000001", "ACME", "hello", "https://crm.test/webhooks/sms/abc"),
            (body.GetProperty("to").GetString(), body.GetProperty("sender_id").GetString(), body.GetProperty("message").GetString(), body.GetProperty("callback_url").GetString()));

        var unauthorized = new SmsToClient(new StubFactory(new RecordingHandler(HttpStatusCode.Unauthorized, """{"message":"Unauthenticated"}""")), NullLogger<SmsToClient>.Instance);
        var ex = await Assert.ThrowsAsync<ExternalServiceException>(() => unauthorized.SendAsync(new Dictionary<string, string> { ["apiKey"] = "k" }, "A", "992900000001", "x", null));
        Assert.Equal(401, ex.ProviderStatusCode);
        Assert.Equal(typeof(ProviderUnauthorizedException), ExternalSendErrorMapper.Map("Sms", ex).GetType());
    }

    private sealed class RecordingHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
