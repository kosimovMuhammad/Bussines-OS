using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Deals;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;

namespace BusinessOS.Tests.Unit;

// Next step of a deal = its earliest open task; the board flags deals with none and deals whose step is late.
public class DealNextStepsTests
{
    private static readonly TimeZoneInfo Dushanbe = WorkflowCron.Zone("Asia/Dushanbe");
    // 19 Nov 2026, 10:00 in Dushanbe (UTC+5)
    private static readonly DateTime Now = new(2026, 11, 19, 5, 0, 0, DateTimeKind.Utc);

    private static Deal OpenDeal() => new() { Stage = DealStage.Proposal };

    [Fact]
    public void Pick_SoonestDue_ThenUndated_IgnoringDoneAndArchived()
    {
        var tasks = new[]
        {
            new TaskItem { Title = "undated", Status = TaskItemStatus.Todo },
            new TaskItem { Title = "later", Status = TaskItemStatus.Todo, DueDate = Now.AddDays(3) },
            new TaskItem { Title = "done", Status = TaskItemStatus.Completed, DueDate = Now.AddDays(-9) },
            new TaskItem { Title = "archived", Status = TaskItemStatus.Todo, IsArchived = true, DueDate = Now.AddDays(-9) },
            new TaskItem { Title = "soon", Status = TaskItemStatus.InProgress, DueDate = Now.AddDays(1) },
        };
        Assert.Equal("soon", DealNextSteps.Pick(tasks)!.Title);
        Assert.Equal("undated", DealNextSteps.Pick(tasks.Where(t => t.DueDate is null))!.Title);
        Assert.Null(DealNextSteps.Pick(tasks.Where(t => t.Title is "done" or "archived")));
    }

    [Fact]
    public void State_UsesTheCompanysLocalDay()
    {
        var deal = OpenDeal();
        Assert.Equal("none", DealNextSteps.State(deal, null, Now, Dushanbe));
        Assert.Equal("overdue", DealNextSteps.State(deal, new NextStepDto("t", "x", Now.AddMinutes(-1)), Now, Dushanbe));
        // 23:30 local today is 18:30 UTC: still "today" in Dushanbe
        Assert.Equal("today", DealNextSteps.State(deal, new NextStepDto("t", "x", new DateTime(2026, 11, 19, 18, 30, 0, DateTimeKind.Utc)), Now, Dushanbe));
        // 00:30 local tomorrow is 19:30 UTC today: "planned", not "today"
        Assert.Equal("planned", DealNextSteps.State(deal, new NextStepDto("t", "x", new DateTime(2026, 11, 19, 19, 30, 0, DateTimeKind.Utc)), Now, Dushanbe));
        Assert.Equal("planned", DealNextSteps.State(deal, new NextStepDto("t", "x", null), Now, Dushanbe));
    }

    [Fact]
    public void State_ClosedDeals_NeedNoNextStep()
    {
        Assert.Equal("closed", DealNextSteps.State(new Deal { Stage = DealStage.Won }, null, Now, Dushanbe));
        var lost = new Deal { Stage = DealStage.Proposal, PipelineStage = new PipelineStage { Type = PipelineStageType.Lost } };
        Assert.Equal("closed", DealNextSteps.State(lost, null, Now, Dushanbe));
    }

    [Fact]
    public async Task List_CarriesEachDealsNextStep()
    {
        using var db = new TestDb();
        var company = db.Add(new Company { Name = "Acme", Timezone = "Asia/Dushanbe" });
        var user = db.Add(new User { CompanyId = company.Id, Name = "Owner", Email = "o@acme.tj", Role = Role.Owner });
        db.TenantContext.Set(company.Id, Role.Owner, null, user.Id);
        var contact = db.Add(new Contact { CompanyId = company.Id, FirstName = "Нигина" });
        var withTask = db.Add(new Deal { CompanyId = company.Id, ContactId = contact.Id, Title = "A", Stage = DealStage.Proposal });
        var idle = db.Add(new Deal { CompanyId = company.Id, ContactId = contact.Id, Title = "B", Stage = DealStage.Lead });
        db.Add(new TaskItem { CompanyId = company.Id, DealId = withTask.Id, Title = "Call back", DueDate = DateTime.UtcNow.AddDays(-1) });
        db.Add(new TaskItem { CompanyId = company.Id, DealId = withTask.Id, Title = "Send quote", DueDate = DateTime.UtcNow.AddDays(2) });

        var list = await new DealsService(db.Context, null!, null!, null!).ListAsync(company.Id, new QueryDealsRequest(null, null));

        var a = list.Single(d => d.Id == withTask.Id);
        Assert.Equal("Call back", a.NextStep!.Title);
        Assert.Equal("overdue", a.NextStepState);
        var b = list.Single(d => d.Id == idle.Id);
        Assert.Null(b.NextStep);
        Assert.Equal("none", b.NextStepState);
    }
}
