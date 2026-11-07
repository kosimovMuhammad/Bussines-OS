using System.Text.Json;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Application.ViewModels.WhatsApp;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Infrastructure.WhatsApp;
using BusinessOS.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// B5: approved WhatsApp templates from Meta + sending a template with variables.
public class WhatsAppTemplateTests : IDisposable
{
    private readonly TestDb db = new();
    private readonly Company company;
    private readonly Contact anna;
    private readonly User owner;
    private readonly FakeWhatsAppClient whatsApp = new() { UniqueIds = true };
    private readonly WhatsAppTemplateService templates;
    private readonly MessageActionsService actions;
    private readonly WhatsAppAccount account;

    public WhatsAppTemplateTests()
    {
        company = db.Add(new Company { Name = "Acme" });
        owner = db.Add(new User { CompanyId = company.Id, Name = "Olga", Email = "o@x.test", Role = Role.Owner });
        anna = db.Add(new Contact { CompanyId = company.Id, FirstName = "Anna", Phone = "+992900000001" });
        account = db.Add(new WhatsAppAccount { CompanyId = company.Id, PhoneNumberId = "pn-1", WabaId = "waba-1", EncryptedAccessToken = "enc:t", IsActive = true });
        db.TenantContext.Set(company.Id, Role.Owner, null);

        whatsApp.Templates.AddRange([
            new WhatsAppTemplateInfo("order_update", "en", "UTILITY", "APPROVED", null, null, "Hi {{1}}, order {{2}} is {{3}}.", "Thanks", []),
            new WhatsAppTemplateInfo("welcome_named", "en_US", "MARKETING", "APPROVED", "TEXT", "Welcome {{name}}", "Hello {{first_name}}, your code is {{code}}", null, [new("URL", "Open", "https://x.test")]),
            new WhatsAppTemplateInfo("promo", "en", "MARKETING", "APPROVED", "IMAGE", null, "Big sale", null, []),
            new WhatsAppTemplateInfo("pending_one", "en", "MARKETING", "PENDING", null, null, "wait", null, []),
            new WhatsAppTemplateInfo("rejected_one", "en", "MARKETING", "REJECTED", null, null, "no", null, []),
        ]);

        templates = new WhatsAppTemplateService(db.Context, whatsApp, new FakeTokenCipher(), new WhatsAppTemplateCache());
        var storage = new FakeFileStorageService();
        var transcoder = new FakeAudioTranscoder();
        var gateway = new ChannelGateway(db.Context, new FakeTelegramApiClient(), whatsApp, new FakeInstagramApiClient(), new FakeGmailClient(), new FakeOutlookClient(), new FakeTokenCipher(), storage, transcoder);
        actions = new MessageActionsService(db.Context, gateway, storage, new MessageAttachmentService(db.Context, storage, transcoder), new FakeRealtimeNotifier(),
            new AuditLogService(db.Context), NullLogger<MessageActionsService>.Instance, templates);
    }

    public void Dispose() => db.Dispose();

    private Conversation Conv() => db.Add(new Conversation
    {
        CompanyId = company.Id, ContactId = anna.Id, Channel = CommunicationChannel.Whatsapp, ChannelAccountId = account.Id, ExternalThreadId = "992900000001",
    });

    [Fact]
    public async Task List_returns_only_approved_templates_with_variables_and_format()
    {
        var list = await templates.ListAsync(company.Id, null);

        Assert.Equal(["order_update", "promo", "welcome_named"], list.Select(t => t.Name));
        var order = list.Single(t => t.Name == "order_update");
        Assert.Equal(["1", "2", "3"], order.Variables);
        Assert.Equal("positional", order.VariableFormat);
        var named = list.Single(t => t.Name == "welcome_named");
        Assert.Equal(["first_name", "code"], named.Variables);
        Assert.Equal("named", named.VariableFormat);
        Assert.Equal(["name"], named.HeaderVariables);
        Assert.Equal("en_US", named.LanguageCode);
        Assert.Equal("Open", Assert.Single(named.Buttons).Text);
    }

    [Fact]
    public async Task List_is_cached_and_scoped_to_the_company_account()
    {
        await templates.ListAsync(company.Id, null);
        await templates.ListAsync(company.Id, account.Id);
        Assert.Equal(1, whatsApp.TemplateListCalls);

        await Assert.ThrowsAsync<CodedAppException>(() => templates.ListAsync("other-company", null));
        await Assert.ThrowsAsync<CodedAppException>(() => templates.ListAsync(company.Id, "someone-elses-account"));
    }

    [Fact]
    public async Task Send_with_variables_builds_components_renders_the_text_and_stores_it()
    {
        var conv = Conv();

        var dto = await actions.SendAsync(new ChatActor(company.Id, owner.Id, Role.Owner), conv.Id,
            new SendMessageRequest(WhatsAppTemplate: new WhatsAppTemplateRef("order_update", "en", ["Anna", "A-17", "shipped"])));

        Assert.Equal("Hi Anna, order A-17 is shipped.", dto.Content);
        Assert.Equal("Sent", dto.Status);
        var components = Assert.Single(whatsApp.SentTemplateComponents)!;
        var body = Assert.Single(components);
        Assert.Equal("body", body.Type);
        Assert.Equal(["Anna", "A-17", "shipped"], body.Parameters.Select(p => p.Value));
        Assert.All(body.Parameters, p => Assert.Null(p.Name));
    }

    [Fact]
    public async Task Named_templates_send_parameter_names_for_header_and_body()
    {
        var resolved = await templates.ResolveAsync(company.Id, account.Id, new WhatsAppTemplateRef("welcome_named", "en_US", ["Ann", "1234"], ["Ann"]));

        Assert.Equal(["header", "body"], resolved.Components.Select(c => c.Type));
        Assert.Equal(["first_name", "code"], resolved.Components[1].Parameters.Select(p => p.Name));
        Assert.Equal("Hello Ann, your code is 1234", resolved.RenderedText);
    }

    [Fact]
    public async Task Wrong_variable_count_unknown_or_unapproved_template_and_missing_media_are_422()
    {
        async Task<string> CodeOf(WhatsAppTemplateRef r) => (await Assert.ThrowsAsync<CodedAppException>(() => templates.ResolveAsync(company.Id, account.Id, r))).Code;

        Assert.Equal("whatsapp_template_variables_mismatch", await CodeOf(new("order_update", "en", ["only-one"])));
        Assert.Equal("whatsapp_template_variables_mismatch", await CodeOf(new("order_update", "en", ["a", " ", "c"])));
        Assert.Equal("whatsapp_template_not_found", await CodeOf(new("nope", "en", ["x"])));
        Assert.Equal("whatsapp_template_not_found", await CodeOf(new("pending_one", "en", ["x"])));
        Assert.Equal("whatsapp_template_not_found", await CodeOf(new("order_update", "de", ["a", "b", "c"])));
        Assert.Equal("whatsapp_template_header_media_required", await CodeOf(new("promo", "en", null, null, "http://insecure.test/a.png")));

        var ok = await templates.ResolveAsync(company.Id, account.Id, new WhatsAppTemplateRef("promo", "en", null, null, "https://cdn.test/a.png"));
        var header = Assert.Single(ok.Components);
        Assert.Equal(("header", "image"), (header.Type, header.Parameters[0].Type));
    }

    [Fact]
    public async Task Failed_validation_sends_nothing_and_stores_no_message()
    {
        var conv = Conv();

        await Assert.ThrowsAsync<CodedAppException>(() => actions.SendAsync(new ChatActor(company.Id, owner.Id, Role.Owner), conv.Id,
            new SendMessageRequest(WhatsAppTemplate: new WhatsAppTemplateRef("order_update", "en", ["too", "few"]))));

        Assert.Empty(whatsApp.SentTenantTemplates);
        Assert.Empty(db.Context.Communications);
    }

    [Fact]
    public async Task A_plain_template_without_variables_still_sends_the_old_way()
    {
        var conv = Conv();

        await actions.SendAsync(new ChatActor(company.Id, owner.Id, Role.Owner), conv.Id, new SendMessageRequest(WhatsAppTemplate: new WhatsAppTemplateRef("hello_world", "en_US")));

        Assert.Equal("hello_world", Assert.Single(whatsApp.SentTenantTemplates).Template);
        Assert.Null(Assert.Single(whatsApp.SentTemplateComponents));
        Assert.Equal(0, whatsApp.TemplateListCalls);
    }

    [Fact]
    public void Meta_template_json_is_parsed_and_parameters_are_serialised_the_way_graph_expects()
    {
        using var doc = JsonDocument.Parse("""
            {"name":"t1","language":"en","category":"UTILITY","status":"APPROVED","components":[
              {"type":"HEADER","format":"TEXT","text":"Hi {{1}}"},{"type":"BODY","text":"Body {{1}}"},{"type":"FOOTER","text":"Foot"},
              {"type":"BUTTONS","buttons":[{"type":"QUICK_REPLY","text":"Yes"},{"type":"URL","text":"Go","url":"https://x.test"}]}]}
            """);

        var t = MetaWhatsAppClient.ParseTemplate(doc.RootElement)!;

        Assert.Equal(("t1", "en", "APPROVED", "TEXT", "Hi {{1}}", "Body {{1}}", "Foot"), (t.Name, t.Language, t.Status, t.HeaderFormat, t.HeaderText, t.BodyText, t.FooterText));
        Assert.Equal(["QUICK_REPLY", "URL"], t.Buttons.Select(b => b.Type));

        var text = MetaWhatsAppClient.BuildTemplateParameter(new WhatsAppTemplateParameter("text", "v", "first_name"));
        Assert.Equal("first_name", text["parameter_name"]);
        var image = MetaWhatsAppClient.BuildTemplateParameter(new WhatsAppTemplateParameter("image", "https://cdn.test/a.png"));
        Assert.False(image.ContainsKey("text"));
        Assert.NotNull(image["image"]);
    }
}
