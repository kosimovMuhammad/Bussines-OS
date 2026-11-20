using System.Text.Json;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace BusinessOS.Tests.Unit;

// Stage robots (workflows run when a deal enters a stage) and the repeat-sale action.
public class StageRobotsTests
{
    private sealed class Sut : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public User Owner { get; }
        public User Manager { get; }
        public Contact Client { get; }
        public Pipeline Pipeline { get; }
        public PipelineStage First => PipelineSupport.Ordered(Pipeline).First(s => s.Type == PipelineStageType.Open);
        public PipelineStage Second => PipelineSupport.Ordered(Pipeline).Where(s => s.Type == PipelineStageType.Open).Skip(1).First();
        public PipelineStage Won => PipelineSupport.Ordered(Pipeline).First(s => s.Type == PipelineStageType.Won);
        public WorkflowExecutionService Engine { get; }
        public StageRobotsService Robots { get; }

        public Sut()
        {
            Company = Db.Add(new Company { Name = "Acme", Timezone = "Asia/Dushanbe" });
            Owner = Db.Add(new User { CompanyId = Company.Id, Name = "Owner", Email = "o@acme.tj", Role = Role.Owner });
            Manager = Db.Add(new User { CompanyId = Company.Id, Name = "Farrukh", Email = "f@acme.tj", Role = Role.Sales });
            Db.TenantContext.Set(Company.Id, Role.Owner, null, Owner.Id);
            Client = Db.Add(new Contact { CompanyId = Company.Id, FirstName = "Нигина" });
            Pipeline = PipelineSupport.EnsureDefaultAsync(Db.Context, Company.Id, CancellationToken.None).GetAwaiter().GetResult();
            var notifications = new NotificationService(Db.Context, new AuditLogService(Db.Context), new NoopBackgroundTaskQueue(), NullLogger<NotificationService>.Instance);
            var executor = new WorkflowActionExecutor(Db.Context, notifications, new FakeEmailService(), new FakeWhatsAppService());
            Engine = new WorkflowExecutionService(Db.Context, executor, new NoopWorkflowRateLimiter());
            Robots = new StageRobotsService(Db.Context);
        }

        public Workflow Robot(PipelineStage stage, WorkflowActionType type, object config, object? trigger = null)
        {
            var workflow = new Workflow { CompanyId = Company.Id, Name = "Robot", IsActive = true, CreatedBy = Owner.Id };
            workflow.Trigger = new WorkflowTrigger
            {
                CompanyId = Company.Id,
                WorkflowId = workflow.Id,
                Type = WorkflowTriggerType.RecordStatusChanged,
                ConfigJson = JsonSerializer.Serialize(trigger ?? new { entityType = "Deal", field = "StageId", toStatus = stage.Id }),
            };
            workflow.Actions.Add(new WorkflowAction { WorkflowId = workflow.Id, Type = type, ConfigJson = JsonSerializer.Serialize(config), OrderIndex = 0 });
            Db.Context.Workflows.Add(workflow);
            Db.Context.SaveChanges();
            return workflow;
        }

        public Deal Deal(PipelineStage stage, string? ownerId = null)
        {
            var deal = new Deal { CompanyId = Company.Id, ContactId = Client.Id, Title = "Семент 40 тонна", Value = 1000, OwnerId = ownerId };
            PipelineSupport.MoveDeal(Db.Context, deal, Pipeline, stage, null, null);
            Db.Context.Deals.Add(deal);
            Db.Context.SaveChanges();
            return deal;
        }

        public Task Entered(Deal deal, string? fromStageId) =>
            Engine.HandleEntityChangedAsync(new EntityChangedEvent(Company.Id, nameof(Deal), deal.Id, EntityChangeKind.Updated,
                [new EntityFieldChange("StageId", fromStageId, deal.StageId)]));

        public Task Created(Deal deal) =>
            Engine.HandleEntityChangedAsync(new EntityChangedEvent(Company.Id, nameof(Deal), deal.Id, EntityChangeKind.Created,
                [new EntityFieldChange("StageId", null, deal.StageId), new EntityFieldChange("Title", null, deal.Title)]));

        public void Dispose() => Db.Dispose();
    }

    private static DateTime Local(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(utc, WorkflowCron.Zone("Asia/Dushanbe"));

    [Fact]
    public async Task EnteringStage_CreatesTaskOnTheDeal_DueInTheCompanyZone()
    {
        using var s = new Sut();
        s.Robot(s.Second, WorkflowActionType.CreateTask,
            new { title = "Call {{deal.title}}", assignTo = "recordOwner", dueInDays = "2", dueTime = "11:30", priority = "High" });
        var deal = s.Deal(s.Second, s.Manager.Id);

        await s.Entered(deal, s.First.Id);

        var task = Assert.Single(s.Db.Context.Tasks);
        Assert.Equal("Call Семент 40 тонна", task.Title);
        Assert.Equal(deal.Id, task.DealId);
        Assert.Equal(s.Client.Id, task.ContactId);
        Assert.Equal(s.Manager.Id, task.AssignedTo);
        Assert.Equal(TaskPriority.High, task.Priority);
        var due = Local(task.DueDate!.Value);
        Assert.Equal(Local(DateTime.UtcNow).Date.AddDays(2), due.Date);
        Assert.Equal(new TimeSpan(11, 30, 0), due.TimeOfDay);
    }

    [Fact]
    public async Task RecordOwnerTask_WithoutOwner_GoesToTheRobotAuthor()
    {
        using var s = new Sut();
        s.Robot(s.Second, WorkflowActionType.CreateTask, new { title = "Call", assignTo = "recordOwner" });
        var deal = s.Deal(s.Second);

        await s.Entered(deal, s.First.Id);

        var task = Assert.Single(s.Db.Context.Tasks);
        Assert.Equal(s.Owner.Id, task.AssignedTo);
        Assert.Null(task.DueDate);
    }

    [Fact]
    public async Task OtherStage_DoesNotFire()
    {
        using var s = new Sut();
        s.Robot(s.Won, WorkflowActionType.CreateTask, new { title = "Thank them" });
        var deal = s.Deal(s.Second);

        await s.Entered(deal, s.First.Id);

        Assert.Empty(s.Db.Context.Tasks);
        Assert.Empty(s.Db.Context.WorkflowExecutions);
    }

    [Fact]
    public async Task DealCreatedStraightIntoStage_RunsItsRobots()
    {
        using var s = new Sut();
        s.Robot(s.First, WorkflowActionType.CreateTask, new { title = "First call", dueInDays = "0" });
        var deal = s.Deal(s.First);

        await s.Created(deal);

        var task = Assert.Single(s.Db.Context.Tasks);
        Assert.True(task.DueDate > DateTime.UtcNow);
    }

    [Fact]
    public async Task TriggerWithFromStage_IgnoresCreation()
    {
        using var s = new Sut();
        s.Robot(s.Second, WorkflowActionType.CreateTask, new { title = "x" },
            new { entityType = "Deal", field = "StageId", fromStatus = s.First.Id, toStatus = s.Second.Id });
        var deal = s.Deal(s.Second);

        await s.Created(deal);

        Assert.Empty(s.Db.Context.Tasks);
    }

    [Fact]
    public async Task RepeatSale_OpensANewDealWithTheSameGoods_AndAFollowUp()
    {
        using var s = new Sut();
        s.Robot(s.Won, WorkflowActionType.CreateDeal,
            new { title = "Такрор: {{deal.title}}", followUpInDays = "30", taskTitle = "Ask {{deal.title}} again" });
        var won = s.Deal(s.Won, s.Manager.Id);
        s.Db.Context.DealProductRows.AddRange(
            new DealProductRow { DealId = won.Id, Name = "Семент", Quantity = 40, UnitPrice = 65, SortOrder = 0 },
            new DealProductRow { DealId = won.Id, Name = "Доставка", Quantity = 1, UnitPrice = 300, DiscountPercent = 10, SortOrder = 1 });
        s.Db.Context.SaveChanges();

        await s.Entered(won, s.Second.Id);

        var fresh = await s.Db.Context.Deals.Include(d => d.ProductRows).SingleAsync(d => d.Id != won.Id);
        Assert.Equal("Такрор: Семент 40 тонна", fresh.Title);
        Assert.Equal(s.Client.Id, fresh.ContactId);
        Assert.Equal(s.Manager.Id, fresh.OwnerId);
        Assert.Equal(s.First.Id, fresh.StageId);
        Assert.Equal(2, fresh.ProductRows.Count);
        Assert.Equal(2870m, fresh.Value); // 40*65 + 300 - 10%
        Assert.Single(s.Db.Context.DealStageHistory.Where(h => h.DealId == fresh.Id));

        var task = Assert.Single(s.Db.Context.Tasks);
        Assert.Equal(fresh.Id, task.DealId);
        Assert.Equal("Ask Семент 40 тонна again", task.Title);
        Assert.Equal(s.Manager.Id, task.AssignedTo);
        Assert.Equal(Local(DateTime.UtcNow).Date.AddDays(30), Local(task.DueDate!.Value).Date);
        Assert.Equal(task.DueDate, fresh.ExpectedCloseDate);
    }

    [Fact]
    public async Task RepeatSale_WithoutProducts_KeepsTheValueOrStartsEmpty()
    {
        using var s = new Sut();
        s.Robot(s.Won, WorkflowActionType.CreateDeal, new { copyProducts = "false" });
        var won = s.Deal(s.Won);

        await s.Entered(won, s.Second.Id);

        var fresh = s.Db.Context.Deals.Single(d => d.Id != won.Id);
        Assert.Equal(won.Title, fresh.Title);
        Assert.Equal(0m, fresh.Value);
        Assert.Empty(s.Db.Context.Tasks);
    }

    [Fact]
    public async Task RepeatSale_OnAContact_FailsThatStepOnly()
    {
        using var s = new Sut();
        var workflow = new Workflow { CompanyId = s.Company.Id, Name = "Bad", IsActive = true, CreatedBy = s.Owner.Id };
        workflow.Actions.Add(new WorkflowAction { WorkflowId = workflow.Id, Type = WorkflowActionType.CreateDeal, ConfigJson = "{}", OrderIndex = 0 });
        s.Db.Context.Workflows.Add(workflow);
        s.Db.Context.SaveChanges();

        await s.Engine.RunWorkflowAsync(workflow, nameof(Contact), s.Client.Id, s.Client, WorkflowTriggerSource.User);

        var run = Assert.Single(s.Db.Context.WorkflowExecutions.Include(e => e.Steps));
        Assert.Equal(ExecutionStatus.Failed, run.Status);
        Assert.Contains("deals only", Assert.Single(run.Steps).Error);
        Assert.Empty(s.Db.Context.Deals);
    }

    [Fact]
    public async Task List_GroupsRobotsByStage_OfThatPipelineOnly_WithTheLastRun()
    {
        using var s = new Sut();
        var call = s.Robot(s.Second, WorkflowActionType.CreateTask, new { title = "Call" });
        s.Robot(s.Won, WorkflowActionType.CreateDeal, new { followUpInDays = "30" });
        // Not stage robots: a field-match trigger and a "from" transition.
        s.Robot(s.Second, WorkflowActionType.CreateTask, new { title = "x" }, new { entityType = "Deal", field = "Stage", toStatus = "Won" });
        s.Robot(s.Second, WorkflowActionType.CreateTask, new { title = "y" },
            new { entityType = "Deal", field = "StageId", fromStatus = s.First.Id, toStatus = s.Second.Id });
        var other = new Pipeline { CompanyId = s.Company.Id, Name = "Other" };
        var otherStage = new PipelineStage { CompanyId = s.Company.Id, PipelineId = other.Id, Name = "New" };
        other.Stages.Add(otherStage);
        s.Db.Context.Pipelines.Add(other);
        s.Db.Context.SaveChanges();
        s.Robot(otherStage, WorkflowActionType.CreateTask, new { title = "z" });

        await s.Entered(s.Deal(s.Second), s.First.Id);

        var list = await s.Robots.ListAsync(s.Company.Id, s.Pipeline.Id);
        Assert.Equal(2, list.Count);
        var first = list.Single(r => r.Id == call.Id);
        Assert.Equal(s.Second.Id, first.StageId);
        Assert.Equal(WorkflowActionType.CreateTask, Assert.Single(first.Actions).Type);
        // "Call" and the "from"-transition robot both ran; only "Call" is listed, with its run.
        Assert.Equal(1, first.RunsLast30Days);
        Assert.Equal(ExecutionStatus.Success, first.LastRunStatus);
        Assert.Equal(0, list.Single(r => r.Id != call.Id).RunsLast30Days);

        await Assert.ThrowsAsync<NotFoundException>(() => s.Robots.ListAsync(s.Company.Id, "missing"));
    }
}
