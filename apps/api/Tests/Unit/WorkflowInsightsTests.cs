using System.Text.Json;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Automation;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// Automation page backend: overview numbers, dry test run, AI draft parsing, run history filters,
// schedules in company time and "for each record" schedules.
public class WorkflowInsightsTests
{
    private sealed class NoGemini : IGeminiClient
    {
        public Task<string> GenerateAsync(string prompt, bool jsonMode = false, int maxOutputTokens = 2048, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class AllFeatures : IFeatureAccessService
    {
        public Task<bool> HasFeatureAsync(string companyId, string featureKey, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<IReadOnlyDictionary<string, bool>> GetFeatureFlagsAsync(string companyId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, bool>>(new Dictionary<string, bool>());
    }

    private sealed class Sut : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public User User { get; }
        public WorkflowService Workflows { get; }
        public WorkflowInsightsService Insights { get; }
        public WorkflowSchedulerService Scheduler { get; }
        public FakeWhatsAppService WhatsApp { get; } = new();

        public Sut()
        {
            Company = Db.Add(new Company { Name = "Acme", Timezone = "Asia/Dushanbe" });
            User = Db.Add(new User { CompanyId = Company.Id, Name = "Farhod Rahimov", Email = "f@acme.tj", Role = Role.Owner });
            Db.TenantContext.Set(Company.Id, Role.Owner, null, User.Id);
            var notifications = new NotificationService(Db.Context, new AuditLogService(Db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance);
            var executor = new WorkflowActionExecutor(Db.Context, notifications, new FakeEmailService(), WhatsApp);
            var execution = new WorkflowExecutionService(Db.Context, executor, new NoopWorkflowRateLimiter());
            Scheduler = new WorkflowSchedulerService(Db.Context, execution);
            Workflows = new WorkflowService(Db.Context, new NoopLimitEnforcementService());
            Insights = new WorkflowInsightsService(Db.Context, new AllFeatures(), new NoGemini());
        }

        public Task<WorkflowDetailDto> CreateAsync(string name, WorkflowTriggerType type, string? entityType, string? cron,
            IReadOnlyList<CreateConditionRequest>? conditions, params CreateWorkflowActionRequest[] actions) =>
            Workflows.CreateAsync(Company.Id, User.Id, new CreateWorkflowRequest(name, null, true,
                new CreateWorkflowTriggerRequest(type, entityType is null ? null : JsonSerializer.Serialize(new { entityType }), cron),
                conditions is null ? null : [new CreateConditionGroupRequest(ConditionLogicOperator.And, conditions, null)],
                actions));

        public void Dispose() => Db.Dispose();
    }

    private static CreateWorkflowActionRequest NewTask(string title) =>
        new(WorkflowActionType.CreateTask, JsonSerializer.Serialize(new { title }), 0);

    private static CreateWorkflowActionRequest WhatsApp(string message) =>
        new(WorkflowActionType.SendWhatsAppMessage, JsonSerializer.Serialize(new { message }), 0);

    [Fact]
    public async Task Overview_CountsRunsSuccessAndErrors_PerWorkflowAndOverall()
    {
        using var s = new Sut();
        var ok = await s.CreateAsync("Lead", WorkflowTriggerType.RecordCreated, "Deal", null, null, NewTask("Call"));
        var bad = await s.CreateAsync("Reminder", WorkflowTriggerType.RecordCreated, "Deal", null,
            [new CreateConditionRequest("Value", ConditionOperator.GreaterThan, "10000")], WhatsApp("Pay"));
        await s.Workflows.ToggleAsync(s.Company.Id, bad.Id);
        var now = DateTime.UtcNow;
        s.Db.Add(new WorkflowExecution { CompanyId = s.Company.Id, WorkflowId = ok.Id, Status = ExecutionStatus.Success, StartedAt = now.AddHours(-1) });
        s.Db.Add(new WorkflowExecution { CompanyId = s.Company.Id, WorkflowId = ok.Id, Status = ExecutionStatus.Success, StartedAt = now.AddDays(-2) });
        s.Db.Add(new WorkflowExecution { CompanyId = s.Company.Id, WorkflowId = bad.Id, Status = ExecutionStatus.Failed, StartedAt = now.AddDays(-1) });
        s.Db.Add(new WorkflowExecution { CompanyId = s.Company.Id, WorkflowId = ok.Id, Status = ExecutionStatus.Success, StartedAt = now.AddDays(-10) });
        s.Db.Add(new WorkflowExecution { CompanyId = s.Company.Id, WorkflowId = ok.Id, Status = ExecutionStatus.Skipped, StartedAt = now.AddHours(-2) });

        var overview = await s.Insights.OverviewAsync(s.Company.Id);

        Assert.Equal((1, 2, 3, 1, 1, 1), (overview.Stats.Active, overview.Stats.Total, overview.Stats.Runs7d, overview.Stats.RunsPrev7d, overview.Stats.Errors7d, overview.Stats.WorkflowsWithErrors));
        Assert.Equal(66.7, overview.Stats.SuccessRate);
        var item = overview.Items.Single(i => i.Id == bad.Id);
        Assert.Equal(("Deal", 1, 1, ExecutionStatus.Failed, "Farhod Rahimov"), (item.EntityType, item.ConditionCount, item.Failed7d, item.LastStatus, item.CreatedByName));
        Assert.Equal([WorkflowActionType.SendWhatsAppMessage], item.ActionTypes);
        Assert.Equal(3, overview.Items.Single(i => i.Id == ok.Id).RunCount);
    }

    [Fact]
    public async Task TestRun_UsesNewestRecord_ResolvesTexts_AndChangesNothing()
    {
        using var s = new Sut();
        var contact = s.Db.Add(new Contact { CompanyId = s.Company.Id, FirstName = "Nigina" });
        s.Db.Add(new Deal { CompanyId = s.Company.Id, ContactId = contact.Id, Title = "Old", Value = 50, CreatedAt = DateTime.UtcNow.AddDays(-3) });
        s.Db.Add(new Deal { CompanyId = s.Company.Id, ContactId = contact.Id, Title = "Pharmacy chain", Value = 25000 });
        var wf = await s.CreateAsync("Big deal", WorkflowTriggerType.RecordCreated, "deal", null,
            [new CreateConditionRequest("Value", ConditionOperator.GreaterThan, "10000")],
            new CreateWorkflowActionRequest(WorkflowActionType.CreateTask, JsonSerializer.Serialize(new { title = "Call about {{deal.title}}" }), 0),
            new CreateWorkflowActionRequest(WorkflowActionType.AssignOwner, "{}", 1));

        var result = await s.Insights.TestAsync(s.Company.Id, wf.Id);

        Assert.Equal(("Deal", "Pharmacy chain", true), (result.EntityType, result.RecordLabel, result.ConditionsPassed));
        Assert.Equal("Call about Pharmacy chain", result.Actions[0].Summary);
        Assert.Null(result.Actions[0].Problem);
        Assert.Equal("missing_user", result.Actions[1].Problem);
        Assert.Empty(s.Db.Context.Tasks);
        Assert.Empty(s.Db.Context.WorkflowExecutions);
    }

    [Fact]
    public void AiDraft_IsParsedIntoAnUnsavedInactiveWorkflow_AndJunkIsRejected()
    {
        var draft = WorkflowInsightsService.ParseDraft("""
            {"name":"Напоминание","description":"d",
             "trigger":{"type":"TimeBased","entityType":"invoice","cron":"0 9 * * 1"},
             "conditions":[{"field":"Status","operator":"Equals","value":"Overdue"},{"field":"x","operator":"Bogus","value":"1"}],
             "actions":[{"type":"SendWhatsAppMessage","config":{"message":"Оплатите {{invoice.amount}}"}},{"type":"Teleport","config":{}}]}
            """)!;

        Assert.False(draft.IsActive);
        Assert.Equal((WorkflowTriggerType.TimeBased, "0 9 * * 1"), (draft.Trigger.Type, draft.Trigger.CronExpression));
        Assert.Contains("\"Invoice\"", draft.Trigger.ConfigJson);
        Assert.Single(draft.ConditionGroups![0].Conditions);
        Assert.Single(draft.Actions);
        Assert.Contains("invoice.amount", draft.Actions[0].ConfigJson);
        Assert.Null(WorkflowInsightsService.ParseDraft("""{"trigger":{"type":"Nope"},"actions":[]}"""));
        Assert.Null(WorkflowInsightsService.ParseDraft("not json"));
    }

    [Fact]
    public async Task Executions_FilterByStatusAndDays_AndCarryTheError()
    {
        using var s = new Sut();
        var wf = await s.CreateAsync("Lead", WorkflowTriggerType.RecordCreated, "Deal", null, null, NewTask("Call"));
        var failed = s.Db.Add(new WorkflowExecution
        {
            CompanyId = s.Company.Id, WorkflowId = wf.Id, Status = ExecutionStatus.Failed, StartedAt = DateTime.UtcNow.AddHours(-1),
            TriggerContextJson = """{"entityType":"Deal","entityId":"d1"}""",
        });
        s.Db.Add(new WorkflowExecutionStep { WorkflowExecutionId = failed.Id, ActionType = WorkflowActionType.SendEmail, Status = StepStatus.Failed, Error = """{"message":"No mailbox"}""" });
        s.Db.Add(new WorkflowExecution { CompanyId = s.Company.Id, WorkflowId = wf.Id, Status = ExecutionStatus.Success, StartedAt = DateTime.UtcNow.AddHours(-2) });
        s.Db.Add(new WorkflowExecution { CompanyId = s.Company.Id, WorkflowId = wf.Id, Status = ExecutionStatus.Failed, StartedAt = DateTime.UtcNow.AddDays(-9) });

        var page = await s.Workflows.ListExecutionsAsync(s.Company.Id, wf.Id, new QueryWorkflowExecutionsRequest(1, 20, ExecutionStatus.Failed, 7));

        var run = Assert.Single(page.Data);
        Assert.Equal(("No mailbox", "Deal", "d1", 1), (run.Error, run.EntityType, run.EntityId, run.StepCount));
    }

    [Fact]
    public async Task Schedule_IsComputedInCompanyTime()
    {
        using var s = new Sut();
        var wf = await s.CreateAsync("Weekly", WorkflowTriggerType.TimeBased, null, "0 9 * * 1", null, NewTask("Plan"));

        var next = wf.Trigger!.NextRunAtUtc!.Value;
        // 09:00 in Dushanbe (UTC+5) is 04:00 UTC, on a Monday.
        Assert.Equal((4, 0, DayOfWeek.Monday), (next.Hour, next.Minute, next.AddHours(5).DayOfWeek));
    }

    [Fact]
    public async Task Schedule_WithRecordType_RunsOncePerMatchingRecord()
    {
        using var s = new Sut();
        var contact = s.Db.Add(new Contact { CompanyId = s.Company.Id, FirstName = "Jamshed" });
        s.Db.Add(new Invoice { CompanyId = s.Company.Id, ContactId = contact.Id, InvoiceNumber = "1", Amount = 12000, Status = InvoiceStatus.Overdue });
        s.Db.Add(new Invoice { CompanyId = s.Company.Id, ContactId = contact.Id, InvoiceNumber = "2", Amount = 500, Status = InvoiceStatus.Overdue });
        s.Db.Add(new Invoice { CompanyId = s.Company.Id, ContactId = contact.Id, InvoiceNumber = "3", Amount = 20000, Status = InvoiceStatus.Paid });
        var wf = await s.CreateAsync("Payment reminder", WorkflowTriggerType.TimeBased, "Invoice", "0 9 * * 1",
            [new CreateConditionRequest("Status", ConditionOperator.Equals, "Overdue"), new CreateConditionRequest("Amount", ConditionOperator.GreaterThan, "10000")],
            WhatsApp("Please pay {{invoice.invoiceNumber}}"));
        var trigger = s.Db.Context.WorkflowTriggers.Single(t => t.WorkflowId == wf.Id);
        trigger.NextRunAtUtc = DateTime.UtcNow.AddMinutes(-1);
        s.Db.Context.SaveChanges();

        await s.Scheduler.RunDueTriggersAsync();

        var sent = Assert.Single(s.WhatsApp.SentMessages);
        Assert.Equal(("Please pay 1", contact.Id), (sent.Message, sent.ContactId));
    }
}
