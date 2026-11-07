using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Infrastructure.Gifs;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// B6: GIF search (GIPHY proxy) and sending a picked GIF.
public class GifTests : IDisposable
{
    private sealed class FakeGifs(bool configured) : IGifProvider
    {
        public bool IsConfigured => configured;
        public Task<GifPageDto> SearchAsync(string query, int limit, int offset, CancellationToken cancellationToken = default) => Task.FromResult(new GifPageDto([], null));
        public Task<GifPageDto> TrendingAsync(int limit, int offset, CancellationToken cancellationToken = default) => Task.FromResult(new GifPageDto([], null));
    }

    private sealed class FakeDownloader : IRemoteImageDownloader
    {
        public List<string> Urls { get; } = [];
        public (byte[] Content, string MimeType)? Next { get; set; } = (new byte[2048], "video/mp4");
        public Task<(byte[] Content, string MimeType)?> DownloadAsync(string url, long maxBytes, CancellationToken cancellationToken = default) => Task.FromResult(Next);
        public Task<(byte[] Content, string MimeType)?> DownloadFileAsync(string url, long maxBytes, CancellationToken cancellationToken = default)
        {
            Urls.Add(url);
            return Task.FromResult(Next);
        }
    }

    private const string Mp4 = "https://media2.giphy.com/media/abc123/giphy.mp4";

    private readonly TestDb db = new();
    private readonly Company company;
    private readonly User owner;
    private readonly Contact anna;
    private readonly FakeTelegramApiClient telegram = new();
    private readonly FakeWhatsAppClient whatsApp = new() { UniqueIds = true };
    private readonly FakeDownloader downloader = new();
    private readonly FakeFileStorageService storage = new();
    private readonly ChannelGateway gateway;
    private readonly FakeAudioTranscoder transcoder = new();

    public GifTests()
    {
        company = db.Add(new Company { Name = "Acme" });
        owner = db.Add(new User { CompanyId = company.Id, Name = "Olga", Email = "o@x.test", Role = Role.Owner });
        anna = db.Add(new Contact { CompanyId = company.Id, FirstName = "Anna", Phone = "+992900000001" });
        db.Add(new WhatsAppAccount { CompanyId = company.Id, PhoneNumberId = "pn", WabaId = "w", EncryptedAccessToken = "enc:t", IsActive = true });
        db.Add(new TelegramAccount { CompanyId = company.Id, BotUsername = "b", EncryptedBotToken = "enc:b" });
        db.TenantContext.Set(company.Id, Role.Owner, null);
        gateway = new ChannelGateway(db.Context, telegram, whatsApp, new FakeInstagramApiClient(), new FakeGmailClient(), new FakeOutlookClient(), new FakeTokenCipher(), storage, transcoder);
    }

    public void Dispose() => db.Dispose();

    private MessageActionsService Actions(bool configured = true) => new(db.Context, gateway, storage, new MessageAttachmentService(db.Context, storage, transcoder),
        new FakeRealtimeNotifier(), new AuditLogService(db.Context), NullLogger<MessageActionsService>.Instance, null, new FakeGifs(configured), downloader);

    private Conversation WaConv()
    {
        var c = db.Add(new Conversation { CompanyId = company.Id, ContactId = anna.Id, Channel = CommunicationChannel.Whatsapp, ChannelAccountId = db.Context.WhatsAppAccounts.First().Id, ExternalThreadId = "992900000001" });
        db.Add(new Communication { CompanyId = company.Id, ContactId = anna.Id, ConversationId = c.Id, Channel = CommunicationChannel.Whatsapp, Direction = CommunicationDirection.Inbound, Content = "hi", Timestamp = DateTime.UtcNow });
        return c;
    }

    private ChatActor Actor => new(company.Id, owner.Id, Role.Owner);

    [Fact]
    public async Task Sending_a_gif_downloads_it_stores_it_and_sends_it_as_video()
    {
        var conv = WaConv();

        var dto = await Actions().SendAsync(Actor, conv.Id, new SendMessageRequest(GifUrl: Mp4));

        Assert.Equal(Mp4, Assert.Single(downloader.Urls));
        var attachment = Assert.Single(dto.Attachments);
        Assert.Equal("Video", attachment.Type);
        Assert.Equal("video/mp4", attachment.MimeType);
        Assert.Single(whatsApp.SentMedia);
        Assert.Equal("Sent", dto.Status);
    }

    [Theory]
    [InlineData("http://media.giphy.com/media/a/giphy.mp4")]
    [InlineData("https://evil.test/giphy.mp4")]
    [InlineData("https://media.giphy.com.evil.test/a.mp4")]
    [InlineData("https://user@media.giphy.com/a.mp4")]
    [InlineData("https://media.giphy.com:8443/a.mp4")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://mediaX.giphy.com/a.mp4")]
    [InlineData("file:///etc/passwd")]
    public async Task Gif_urls_outside_the_provider_cdn_are_refused_without_any_download(string url)
    {
        var conv = WaConv();

        var ex = await Assert.ThrowsAsync<CodedAppException>(() => Actions().SendAsync(Actor, conv.Id, new SendMessageRequest(GifUrl: url)));

        Assert.Equal("gif_url_not_allowed", ex.Code);
        Assert.Empty(downloader.Urls);
        Assert.Empty(db.Context.Communications.Where(m => m.Direction == CommunicationDirection.Outbound));
    }

    [Theory]
    [InlineData("https://media.giphy.com/media/a/giphy.mp4")]
    [InlineData("https://media0.giphy.com/media/a/giphy.mp4")]
    [InlineData("https://media4.giphy.com/media/a/giphy.gif")]
    [InlineData("https://i.giphy.com/a.mp4")]
    public void Provider_cdn_hosts_are_accepted(string url) => Assert.True(GifUrlPolicy.IsAllowed(url));

    [Fact]
    public async Task Without_an_api_key_sending_a_gif_is_422_gifs_not_configured()
    {
        var conv = WaConv();

        var ex = await Assert.ThrowsAsync<CodedAppException>(() => Actions(configured: false).SendAsync(Actor, conv.Id, new SendMessageRequest(GifUrl: Mp4)));

        Assert.Equal("gifs_not_configured", ex.Code);
    }

    [Fact]
    public async Task A_channel_that_cannot_send_gifs_and_a_failed_download_are_clean_422s()
    {
        var sms = db.Add(new Conversation { CompanyId = company.Id, ContactId = anna.Id, Channel = CommunicationChannel.Sms, ChannelAccountId = "x", ExternalThreadId = "992900000001" });
        await Assert.ThrowsAsync<ChannelFeatureNotSupportedException>(() => Actions().SendAsync(Actor, sms.Id, new SendMessageRequest(GifUrl: Mp4)));

        downloader.Next = null;
        var ex = await Assert.ThrowsAsync<CodedAppException>(() => Actions().SendAsync(Actor, WaConv().Id, new SendMessageRequest(GifUrl: Mp4)));
        Assert.Equal("gif_download_failed", ex.Code);
    }

    [Fact]
    public async Task A_gif_that_is_a_gif_image_is_rejected_by_whatsapp_media_rules()
    {
        downloader.Next = (new byte[2048], "image/gif");

        await Assert.ThrowsAnyAsync<Exception>(() => Actions().SendAsync(Actor, WaConv().Id, new SendMessageRequest(GifUrl: "https://media.giphy.com/media/a/giphy.gif")));

        Assert.Empty(whatsApp.SentMedia);
    }

    [Fact]
    public void Giphy_response_is_parsed_with_string_sizes_and_paging()
    {
        const string body = """
            {"data":[
              {"id":"g1","images":{"original":{"url":"https://media1.giphy.com/g1.gif","mp4":"https://media1.giphy.com/g1.mp4","width":"480","height":"270"},
                "fixed_width_small":{"url":"https://media1.giphy.com/g1_s.gif"}}},
              {"id":"no-mp4","images":{"original":{"url":"https://media1.giphy.com/x.gif","width":"1","height":"1"}}}],
             "pagination":{"total_count":100,"count":1,"offset":20}}
            """;

        var page = GiphyClient.Parse(body, 20);

        var item = Assert.Single(page.Items);
        Assert.Equal(("g1", 480, 270), (item.Id, item.Width, item.Height));
        Assert.Equal("https://media1.giphy.com/g1_s.gif", item.PreviewUrl);
        Assert.Equal("https://media1.giphy.com/g1.mp4", item.Mp4Url);
        Assert.Equal("21", page.Next);
        Assert.Null(GiphyClient.Parse("""{"data":[],"pagination":{"total_count":5,"count":0,"offset":0}}""", 0).Next);
    }

    [Fact]
    public async Task Giphy_client_without_a_key_reports_not_configured_and_makes_no_request()
    {
        var client = new GiphyClient(new ThrowingFactory(), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), NullLogger<GiphyClient>.Instance);

        Assert.False(client.IsConfigured);
        var ex = await Assert.ThrowsAsync<CodedAppException>(() => client.SearchAsync("cat", 10, 0));
        Assert.Equal("gifs_not_configured", ex.Code);
    }

    private sealed class ThrowingFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("no HTTP expected");
    }

    [Fact]
    public void Capabilities_flag_gif_support_per_channel()
    {
        Assert.True(ChannelCapabilities.For(CommunicationChannel.Telegram).CanSendGif);
        Assert.True(ChannelCapabilities.For(CommunicationChannel.Whatsapp).CanSendGif);
        Assert.False(ChannelCapabilities.For(CommunicationChannel.Sms).CanSendGif);
        Assert.False(ChannelCapabilities.For(CommunicationChannel.Email).CanSendGif);
    }
}
