using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Marketing;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// Mass mailings (audience, reachability, sending, stop) and website lead forms (public submit -> contact, deal, task).
public class MarketingTests
{
    private sealed class FakeSender : ICampaignSender
    {
        public List<(string ContactId, string Text, string? Subject)> Sent { get; } = [];
        public HashSet<string> FailFor { get; } = [];
        public Func<Task>? AfterSend { get; set; }

        public async Task<string> SendAsync(ChatActor actor, Contact contact, CommunicationChannel channel, string? subject, string text, CancellationToken ct)
        {
            if (FailFor.Contains(contact.Id))
            {
                throw new CodedAppException("whatsapp_window_expired", "outside the 24h window", 422);
            }

            Sent.Add((contact.Id, text, subject));
            if (AfterSend is not null)
            {
                await AfterSend();
            }

            return Guid.NewGuid().ToString();
        }
    }

    private sealed class Sut : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public User Owner { get; }
        public User Sales { get; }
        public CampaignsService Campaigns { get; }
        public WebFormsService Forms { get; }
        public FakeSender Sender { get; } = new();

        public Sut()
        {
            Company = Db.Add(new Company { Name = "Acme" });
            Owner = Db.Add(new User { CompanyId = Company.Id, Name = "Owner", Email = "o@acme.tj", Role = Role.Owner });
            Sales = Db.Add(new User { CompanyId = Company.Id, Name = "Farrukh", Email = "f@acme.tj", Role = Role.Sales });
            Db.TenantContext.Set(Company.Id, Role.Owner, null, Owner.Id);
            Campaigns = new CampaignsService(Db.Context, new NoopBackgroundTaskQueue(), NullLogger<CampaignsService>.Instance) { Pace = TimeSpan.Zero };
            var notifications = new NotificationService(Db.Context, new AuditLogService(Db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance);
            Forms = new WebFormsService(Db.Context, Db.TenantContext, notifications);
        }

        public Contact Contact(string first, string? phone = null, string? email = null, params string[] tags) =>
            Db.Add(new Contact { CompanyId = Company.Id, FirstName = first, Phone = phone, Email = email, Tags = [.. tags] });

        public void ConnectSms() => Db.Add(new SmsAccount { CompanyId = Company.Id, SenderId = "ACME" });

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task Preview_CountsWhoTheChannelCanReach_AndFlagsAMissingAccount()
    {
        using var s = new Sut();
        s.Contact("Нигина", "+992 90 000 0001", tags: "vip");
        s.Contact("Фаррух", null, "f@x.tj", "VIP");
        s.Contact("Аброр", "+992 93 111 2233", tags: "new");

        var noAccount = await s.Campaigns.PreviewAsync(s.Company.Id, new CampaignPreviewRequest(CommunicationChannel.Sms, new CampaignAudienceDto(Tags: ["vip"])));
        Assert.Equal("no_sms_account", noAccount.ChannelProblem);
        Assert.Equal(2, noAccount.Matched);
        Assert.Equal(1, noAccount.Reachable);

        s.ConnectSms();
        var ok = await s.Campaigns.PreviewAsync(s.Company.Id, new CampaignPreviewRequest(CommunicationChannel.Sms, new CampaignAudienceDto()));
        Assert.Null(ok.ChannelProblem);
        Assert.Equal(3, ok.Matched);
        Assert.Equal(2, ok.Reachable);
        Assert.Contains("Нигина", ok.Sample);
    }

    [Fact]
    public async Task Create_SnapshotsRecipients_SkipsUnreachable_AndOnlyManagersSend()
    {
        using var s = new Sut();
        s.ConnectSms();
        s.Contact("Нигина", "+992 90 000 0001");
        s.Contact("Фаррух", null, "f@x.tj");
        var request = new CreateCampaignRequest("Скидка", CommunicationChannel.Sms, null, "Салом, {{contact.firstName}}!", new CampaignAudienceDto());

        await Assert.ThrowsAsync<ForbiddenException>(() => s.Campaigns.CreateAsync(s.Company.Id, s.Sales.Id, Role.Sales, request));

        var created = await s.Campaigns.CreateAsync(s.Company.Id, s.Owner.Id, Role.Owner, request);
        Assert.Equal(CampaignStatus.Sending, created.Status);
        Assert.Equal(2, created.Total);
        Assert.Equal(1, created.Skipped);
        Assert.Equal(1, created.Pending);
        var skipped = s.Db.Context.CampaignRecipients.Single(r => r.Status == CampaignRecipientStatus.Skipped);
        Assert.Equal("no_phone", skipped.Error);
    }

    [Fact]
    public async Task Create_RefusesWithoutAccountOrRecipients()
    {
        using var s = new Sut();
        s.Contact("Нигина", "+992 90 000 0001");
        var ex = await Assert.ThrowsAsync<CodedAppException>(() => s.Campaigns.CreateAsync(s.Company.Id, s.Owner.Id, Role.Owner,
            new CreateCampaignRequest("x", CommunicationChannel.Sms, null, "hi", new CampaignAudienceDto())));
        Assert.Equal("no_sms_account", ex.Code);

        s.ConnectSms();
        ex = await Assert.ThrowsAsync<CodedAppException>(() => s.Campaigns.CreateAsync(s.Company.Id, s.Owner.Id, Role.Owner,
            new CreateCampaignRequest("x", CommunicationChannel.Sms, null, "hi", new CampaignAudienceDto(Tags: ["nobody"]))));
        Assert.Equal("campaign_no_recipients", ex.Code);
    }

    [Fact]
    public async Task Process_PersonalisesSends_RecordsFailures_AndCompletes()
    {
        using var s = new Sut();
        s.ConnectSms();
        var nigina = s.Contact("Нигина", "+992 90 000 0001");
        var abror = s.Contact("Аброр", "+992 93 111 2233");
        s.Sender.FailFor.Add(abror.Id);
        var c = await s.Campaigns.CreateAsync(s.Company.Id, s.Owner.Id, Role.Owner,
            new CreateCampaignRequest("Скидка", CommunicationChannel.Sms, null, "Салом, {{contact.firstName}}!", new CampaignAudienceDto()));

        await s.Campaigns.ProcessAsync(c.Id, s.Sender, s.Db.TenantContext, CancellationToken.None);

        var sent = Assert.Single(s.Sender.Sent);
        Assert.Equal(nigina.Id, sent.ContactId);
        Assert.Equal("Салом, Нигина!", sent.Text);
        var detail = await s.Campaigns.GetAsync(s.Company.Id, c.Id);
        Assert.Equal(CampaignStatus.Completed, detail.Campaign.Status);
        Assert.Equal(1, detail.Campaign.Sent);
        Assert.Equal(1, detail.Campaign.Failed);
        Assert.Equal(0, detail.Campaign.Pending);
        Assert.Equal("whatsapp_window_expired", detail.Recipients[0].Error); // failures listed first
        Assert.NotNull(detail.Campaign.CompletedAt);

        // Running again (e.g. after a restart) sends nothing twice.
        await s.Campaigns.ProcessAsync(c.Id, s.Sender, s.Db.TenantContext, CancellationToken.None);
        Assert.Single(s.Sender.Sent);
    }

    [Fact]
    public async Task Cancel_StopsBeforeTheNextMessage()
    {
        using var s = new Sut();
        s.ConnectSms();
        s.Contact("А", "+992 90 000 0001");
        s.Contact("Б", "+992 90 000 0002");
        s.Contact("В", "+992 90 000 0003");
        var c = await s.Campaigns.CreateAsync(s.Company.Id, s.Owner.Id, Role.Owner,
            new CreateCampaignRequest("x", CommunicationChannel.Sms, null, "hi", new CampaignAudienceDto()));

        // Stopped from "another request" right after the first message went out.
        s.Sender.AfterSend = async () =>
        {
            s.Sender.AfterSend = null;
            await using var other = s.Db.OpenSecondContext();
            var row = await other.Campaigns.SingleAsync(x => x.Id == c.Id);
            row.Status = CampaignStatus.Cancelled;
            await other.SaveChangesAsync();
        };
        await s.Campaigns.ProcessAsync(c.Id, s.Sender, s.Db.TenantContext, CancellationToken.None);

        Assert.Single(s.Sender.Sent);
        Assert.Equal(2, s.Db.Context.CampaignRecipients.Count(r => r.Status == CampaignRecipientStatus.Pending));
        s.Db.Context.ChangeTracker.Clear(); // a later request sees the stopped campaign
        await Assert.ThrowsAsync<CodedAppException>(() => s.Campaigns.CancelAsync(s.Company.Id, Role.Owner, c.Id));
    }

    [Fact]
    public void Personalise_FillsKnownFields_AndLeavesTheRest()
    {
        var text = CampaignsService.Personalise("{{contact.name}} из {{contact.company}} {{deal.title}}",
            new Contact { FirstName = "Нигина", LastName = "Каримова", CompanyName = "Помир" });
        Assert.Equal("Нигина Каримова из Помир {{deal.title}}", text);
    }

    private static WebFormInput Input(string? stageId = null, string? ownerId = null) =>
        new("Сайт", "Ариза гузоред", null, "Фиристодан", "Ташаккур!", true, true, false, true, true, null, stageId, ownerId, "site", "#8B1E1E", true);

    [Fact]
    public async Task Submit_CreatesContactDealAndUrgentTask_ForTheNextSalesPerson()
    {
        using var s = new Sut();
        var form = await s.Forms.CreateAsync(s.Company.Id, Role.Owner, Input());
        Assert.Equal(22, form.PublicKey.Length);

        var publicForm = await s.Forms.GetPublicAsync(form.PublicKey);
        Assert.Equal("Acme", publicForm.CompanyName);

        var result = await s.Forms.SubmitAsync(form.PublicKey,
            new WebFormSubmitRequest("Нигина Каримова", "+992 90 000 0001", null, null, "Нарх?", null, "https://acme.tj/price", "google", "cpc", "winter"));
        Assert.Equal("Ташаккур!", result.Message);

        var contact = s.Db.Context.Contacts.Single();
        Assert.Equal("Нигина", contact.FirstName);
        Assert.Equal("Каримова", contact.LastName);
        Assert.Contains("site", contact.Tags);
        Assert.Equal(s.Sales.Id, contact.OwnerId);

        var deal = s.Db.Context.Deals.Single();
        Assert.Equal("Сайт: Нигина Каримова", deal.Title);
        Assert.Equal(s.Sales.Id, deal.OwnerId);

        var task = s.Db.Context.Tasks.Single();
        Assert.Equal(deal.Id, task.DealId);
        Assert.Equal(TaskPriority.High, task.Priority);
        Assert.Contains("Нарх?", task.Description);
        Assert.Contains("utm_source: google", task.Description);
        Assert.True(task.DueDate <= DateTime.UtcNow.AddHours(1));

        Assert.Equal(1, s.Db.Context.WebForms.AsNoTracking().Single().Submissions);
        Assert.Single(s.Db.Context.Notifications.Where(n => n.UserId == s.Sales.Id && n.Type == NotificationType.WebFormSubmitted));
    }

    [Fact]
    public async Task Submit_FindsTheExistingContactByPhoneTail_OrEmail()
    {
        using var s = new Sut();
        var existing = s.Contact("Нигина", "992900000001");
        var form = await s.Forms.CreateAsync(s.Company.Id, Role.Owner, Input(ownerId: s.Owner.Id));

        await s.Forms.SubmitAsync(form.PublicKey, new WebFormSubmitRequest("Нигина", "+992 (90) 000-00-01", "n@x.tj", null, null, null, null, null, null, null));

        var contact = Assert.Single(s.Db.Context.Contacts);
        Assert.Equal(existing.Id, contact.Id);
        Assert.Equal("n@x.tj", contact.Email);
        Assert.Equal(s.Owner.Id, s.Db.Context.Deals.Single().OwnerId);

        await s.Forms.SubmitAsync(form.PublicKey, new WebFormSubmitRequest("N", null, "N@X.tj", null, null, null, null, null, null, null));
        Assert.Single(s.Db.Context.Contacts);
        Assert.Equal(2, s.Db.Context.Deals.Count());
        Assert.Equal(2, s.Db.Context.WebForms.AsNoTracking().Single().Submissions); // each submission adds one in the database
    }

    [Fact]
    public async Task Submit_HoneypotIsIgnored_AndAContactWayIsRequired_AndInactiveFormsAreHidden()
    {
        using var s = new Sut();
        var form = await s.Forms.CreateAsync(s.Company.Id, Role.Owner, Input());

        await s.Forms.SubmitAsync(form.PublicKey, new WebFormSubmitRequest("Bot", "+992900000001", null, null, null, "http://spam", null, null, null, null));
        Assert.Empty(s.Db.Context.Contacts);

        var ex = await Assert.ThrowsAsync<CodedAppException>(() =>
            s.Forms.SubmitAsync(form.PublicKey, new WebFormSubmitRequest("X", null, null, null, null, null, null, null, null, null)));
        Assert.Equal("web_form_contact_required", ex.Code);

        await s.Forms.UpdateAsync(s.Company.Id, Role.Admin, form.Id, Input() with { IsActive = false });
        await Assert.ThrowsAsync<NotFoundException>(() => s.Forms.GetPublicAsync(form.PublicKey));
    }

    [Fact]
    public async Task Forms_OnlyManagersEdit_AndDealsLandOnOpenStages()
    {
        using var s = new Sut();
        await Assert.ThrowsAsync<ForbiddenException>(() => s.Forms.CreateAsync(s.Company.Id, Role.Sales, Input()));

        var pipeline = await PipelineSupport.EnsureDefaultAsync(s.Db.Context, s.Company.Id, CancellationToken.None);
        var won = pipeline.Stages.First(x => x.Type == PipelineStageType.Won);
        var ex = await Assert.ThrowsAsync<CodedAppException>(() => s.Forms.CreateAsync(s.Company.Id, Role.Owner, Input(stageId: won.Id)));
        Assert.Equal("web_form_stage_closed", ex.Code);

        var second = PipelineSupport.Ordered(pipeline).Where(x => x.Type == PipelineStageType.Open).Skip(1).First();
        var form = await s.Forms.CreateAsync(s.Company.Id, Role.Owner, Input(stageId: second.Id));
        Assert.Equal(pipeline.Id, form.PipelineId);
        await s.Forms.SubmitAsync(form.PublicKey, new WebFormSubmitRequest("A", "+992900000009", null, null, null, null, null, null, null, null));
        Assert.Equal(second.Id, s.Db.Context.Deals.Single().StageId);
    }

    [Fact]
    public void Validators_CatchBadInput()
    {
        Assert.False(new WebFormInputValidator().Validate(Input() with { AskPhone = false, AskEmail = false }).IsValid);
        Assert.False(new WebFormInputValidator().Validate(Input() with { Color = "red" }).IsValid);
        Assert.False(new WebFormSubmitRequestValidator().Validate(new WebFormSubmitRequest("A", "call me", null, null, null, null, null, null, null, null)).IsValid);
        Assert.False(new CreateCampaignRequestValidator().Validate(new CreateCampaignRequest("x", CommunicationChannel.Email, null, "hi", new CampaignAudienceDto())).IsValid);
        Assert.True(new CreateCampaignRequestValidator().Validate(new CreateCampaignRequest("x", CommunicationChannel.Sms, null, "hi", new CampaignAudienceDto())).IsValid);
    }
}
