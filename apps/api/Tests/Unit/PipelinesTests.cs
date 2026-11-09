using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Services;
using BusinessOS.Application.ViewModels.Deals;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Infrastructure.Migrations;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Tests.Unit;

public class PipelinesTests
{
    private sealed class FakeUser(string? id) : ICurrentUserContext
    {
        public string? UserId { get; } = id;
        public string? CompanyId => null;
        public Role? Role => Domain.Enums.Role.Owner;
        public string? BranchId => null;
    }

    private sealed record Fixture(TestDb Db, Company Company, Contact Contact, User User, DealsService Deals, PipelinesService Pipelines) : IDisposable
    {
        public void Dispose() => Db.Dispose();
    }

    private static Fixture Setup()
    {
        var db = new TestDb();
        var company = new Company { Name = "Acme" };
        db.Context.Companies.Add(company);
        var contact = new Contact { CompanyId = company.Id, FirstName = "A" };
        var user = new User { CompanyId = company.Id, Name = "Sam", Email = "sam@acme.test" };
        db.Context.Contacts.Add(contact);
        db.Context.Users.Add(user);
        db.Context.SaveChanges();
        var me = new FakeUser(user.Id);
        return new Fixture(db, company, contact, user,
            new DealsService(db.Context, null!, new NoopLimitEnforcementService(), null!, me),
            new PipelinesService(db.Context, me));
    }

    private static async Task<(PipelineDto Pipeline, PipelineStageDto Lead, PipelineStageDto Qualified, PipelineStageDto Won, PipelineStageDto Lost)> DefaultAsync(Fixture f)
    {
        var p = (await f.Pipelines.ListAsync(f.Company.Id)).Single();
        PipelineStageDto By(string n) => p.Stages.Single(s => s.Name == n);
        return (p, By("Lead"), By("Qualified"), By("Won"), By("Lost"));
    }

    private static Task<DealDto> NewDeal(Fixture f, string title = "Deal", string? stageId = null, string? pipelineId = null) =>
        f.Deals.CreateAsync(f.Company.Id, new CreateDealRequest(f.Contact.Id, title, 100, StageId: stageId, PipelineId: pipelineId));

    // ---- default pipeline ----

    [Fact]
    public async Task List_CreatesTheDefaultPipelineWithTheSixHistoricalStages()
    {
        using var f = Setup();
        var p = Assert.Single(await f.Pipelines.ListAsync(f.Company.Id));

        Assert.True(p.IsDefault);
        Assert.Equal(["Lead", "Qualified", "Proposal", "Negotiation", "Won", "Lost"], p.Stages.Select(s => s.Name));
        Assert.Equal([PipelineStageType.Open, PipelineStageType.Open, PipelineStageType.Open, PipelineStageType.Open, PipelineStageType.Won, PipelineStageType.Lost],
            p.Stages.Select(s => Enum.Parse<PipelineStageType>(s.Type)));
        Assert.Equal([10, 25, 50, 75, 100, 0], p.Stages.Select(s => s.DefaultProbability));
    }

    [Fact]
    public async Task List_IsIdempotent()
    {
        using var f = Setup();
        await f.Pipelines.ListAsync(f.Company.Id);
        await f.Pipelines.ListAsync(f.Company.Id);
        Assert.Equal(1, await f.Db.Context.Pipelines.CountAsync());
        Assert.Equal(6, await f.Db.Context.PipelineStages.CountAsync());
    }

    // ---- backfill migration ----

    [Fact]
    public void Backfill_MovesEveryExistingDealOntoTheMatchingStage_WithoutTouchingDealStage()
    {
        using var db = new TestDb();
        var a = new Company { Name = "A" };
        var b = new Company { Name = "B" };
        db.Context.Companies.AddRange(a, b);
        var ca = new Contact { CompanyId = a.Id, FirstName = "x" };
        var cb = new Contact { CompanyId = b.Id, FirstName = "y" };
        db.Context.Contacts.AddRange(ca, cb);
        foreach (var stage in Enum.GetValues<DealStage>())
        {
            db.Context.Deals.Add(new Deal { CompanyId = a.Id, ContactId = ca.Id, Title = $"A-{stage}", Stage = stage, Probability = 42 });
        }

        db.Context.Deals.Add(new Deal { CompanyId = b.Id, ContactId = cb.Id, Title = "B-Won", Stage = DealStage.Won });
        db.Context.SaveChanges();

        Run(db);

        Assert.Equal(2, db.Context.Pipelines.IgnoreQueryFilters().Count());
        Assert.Equal(12, db.Context.PipelineStages.IgnoreQueryFilters().Count());
        var deals = db.Context.Deals.IgnoreQueryFilters().Include(d => d.PipelineStage).Include(d => d.Pipeline).ToList();
        Assert.Equal(7, deals.Count);
        Assert.All(deals, d =>
        {
            Assert.NotNull(d.PipelineStage);
            Assert.Equal(d.Stage, d.PipelineStage!.LegacyStage);
            Assert.Equal(d.CompanyId, d.Pipeline!.CompanyId);
            Assert.Equal(d.CompanyId, d.PipelineStage.CompanyId);
            Assert.True(d.Pipeline.IsDefault);
        });
        Assert.All(deals.Where(d => d.CompanyId == a.Id), d => Assert.Equal(42, d.Probability));
    }

    [Fact]
    public void Backfill_IsIdempotent()
    {
        using var db = new TestDb();
        var c = new Company { Name = "A" };
        db.Context.Companies.Add(c);
        var contact = new Contact { CompanyId = c.Id, FirstName = "x" };
        db.Context.Contacts.Add(contact);
        db.Context.Deals.Add(new Deal { CompanyId = c.Id, ContactId = contact.Id, Title = "d", Stage = DealStage.Proposal });
        db.Context.SaveChanges();

        Run(db);
        Run(db);

        Assert.Equal(1, db.Context.Pipelines.IgnoreQueryFilters().Count());
        Assert.Equal(6, db.Context.PipelineStages.IgnoreQueryFilters().Count());
    }

    [Fact]
    public void Backfill_LeavesAnExistingPipelineAlone()
    {
        using var db = new TestDb();
        var c = new Company { Name = "A" };
        db.Context.Companies.Add(c);
        db.Context.Pipelines.Add(DefaultPipeline.Create(c.Id, "Mine"));
        db.Context.SaveChanges();

        Run(db);

        var p = Assert.Single(db.Context.Pipelines.IgnoreQueryFilters().ToList());
        Assert.Equal("Mine", p.Name);
        Assert.Equal(6, db.Context.PipelineStages.IgnoreQueryFilters().Count());
    }

    private static void Run(TestDb db)
    {
        foreach (var statement in PipelineBackfillSql.Statements(BackfillDialect.Sqlite))
        {
            db.Context.Database.ExecuteSqlRaw(statement);
        }

        db.Context.ChangeTracker.Clear();
    }

    // ---- creating deals ----

    [Fact]
    public async Task CreateDeal_WithoutStage_LandsOnTheDefaultPipelinesFirstStage_AndWritesHistory()
    {
        using var f = Setup();
        var (pipeline, lead, _, _, _) = await DefaultAsync(f);

        var deal = await NewDeal(f);

        Assert.Equal(pipeline.Id, deal.PipelineId);
        Assert.Equal(lead.Id, deal.StageId);
        Assert.Equal("Lead", deal.Stage);
        Assert.Equal(10, deal.Probability);
        var history = Assert.Single(await f.Deals.GetStageHistoryAsync(f.Company.Id, deal.Id));
        Assert.Null(history.FromStageId);
        Assert.Equal("Lead", history.ToStageName);
        Assert.Equal(f.User.Id, history.ChangedById);
    }

    [Fact]
    public async Task CreateDeal_OldStyleStageValueStillWorks()
    {
        using var f = Setup();
        await DefaultAsync(f);

        var deal = await f.Deals.CreateAsync(f.Company.Id, new CreateDealRequest(f.Contact.Id, "Old", Stage: DealStage.Proposal));

        Assert.Equal("Proposal", deal.StageName);
        Assert.Equal("Proposal", deal.Stage);
        Assert.Equal(50, deal.Probability);
    }

    [Fact]
    public async Task CreateDeal_StageFromAnotherPipelineThanTheGivenOne_IsRejected()
    {
        using var f = Setup();
        var (pipeline, _, _, _, _) = await DefaultAsync(f);
        var other = await f.Pipelines.CreateAsync(f.Company.Id, new CreatePipelineRequest("Other"));

        await Assert.ThrowsAsync<ValidationAppException>(() => NewDeal(f, stageId: other.Stages[0].Id, pipelineId: pipeline.Id));
    }

    // ---- moving deals ----

    [Fact]
    public async Task Move_UpdatesStageProbabilityLegacyStage_AndWritesHistory()
    {
        using var f = Setup();
        var (_, _, qualified, won, _) = await DefaultAsync(f);
        var deal = await NewDeal(f);

        var moved = await f.Deals.MoveAsync(f.Company.Id, deal.Id, new MoveDealRequest(qualified.Id));
        Assert.Equal("Qualified", moved.Stage);
        Assert.Equal(25, moved.Probability);

        var closed = await f.Deals.MoveAsync(f.Company.Id, deal.Id, new MoveDealRequest(won.Id));
        Assert.Equal("Won", closed.Stage);
        Assert.Equal(100, closed.Probability);

        var history = await f.Deals.GetStageHistoryAsync(f.Company.Id, deal.Id);
        Assert.Equal(3, history.Count);
        Assert.Equal(["Won", "Qualified", "Lead"], history.Select(h => h.ToStageName));
        Assert.Equal("Qualified", history[0].FromStageName);
    }

    [Fact]
    public async Task Move_ToTheSameStage_IsANoOp()
    {
        using var f = Setup();
        var (_, lead, _, _, _) = await DefaultAsync(f);
        var deal = await NewDeal(f);

        await f.Deals.MoveAsync(f.Company.Id, deal.Id, new MoveDealRequest(lead.Id));

        Assert.Single(await f.Deals.GetStageHistoryAsync(f.Company.Id, deal.Id));
    }

    [Fact]
    public async Task Move_ToLost_RequiresAReason_AndStoresIt()
    {
        using var f = Setup();
        var (_, _, _, _, lost) = await DefaultAsync(f);
        var deal = await NewDeal(f);

        await Assert.ThrowsAsync<ValidationAppException>(() => f.Deals.MoveAsync(f.Company.Id, deal.Id, new MoveDealRequest(lost.Id)));
        await Assert.ThrowsAsync<ValidationAppException>(() => f.Deals.MoveAsync(f.Company.Id, deal.Id, new MoveDealRequest(lost.Id, "   ")));

        var moved = await f.Deals.MoveAsync(f.Company.Id, deal.Id, new MoveDealRequest(lost.Id, "  Too expensive "));
        Assert.Equal("Too expensive", moved.LostReason);
        Assert.Equal("Lost", moved.StageType);
        Assert.Equal(0, moved.Probability);
        Assert.Equal("Too expensive", (await f.Deals.GetStageHistoryAsync(f.Company.Id, deal.Id))[0].LostReason);
    }

    [Fact]
    public async Task Move_OutOfLost_ClearsTheLostReason()
    {
        using var f = Setup();
        var (_, lead, _, _, lost) = await DefaultAsync(f);
        var deal = await NewDeal(f);
        await f.Deals.MoveAsync(f.Company.Id, deal.Id, new MoveDealRequest(lost.Id, "No budget"));

        var reopened = await f.Deals.MoveAsync(f.Company.Id, deal.Id, new MoveDealRequest(lead.Id));

        Assert.Null(reopened.LostReason);
    }

    [Fact]
    public async Task Move_AcrossPipelines_ChangesThePipeline()
    {
        using var f = Setup();
        await DefaultAsync(f);
        var other = await f.Pipelines.CreateAsync(f.Company.Id, new CreatePipelineRequest("Retail"));
        var deal = await NewDeal(f);

        var moved = await f.Deals.MoveAsync(f.Company.Id, deal.Id, new MoveDealRequest(other.Stages[0].Id));

        Assert.Equal(other.Id, moved.PipelineId);
        Assert.Equal("New", moved.StageName);
        Assert.Equal("Lead", moved.Stage); // first open stage reports as Lead to the old reports
    }

    [Fact]
    public async Task Move_UnknownDealOrStage_IsNotFound()
    {
        using var f = Setup();
        var (_, lead, _, _, _) = await DefaultAsync(f);
        var deal = await NewDeal(f);

        await Assert.ThrowsAsync<NotFoundException>(() => f.Deals.MoveAsync(f.Company.Id, "nope", new MoveDealRequest(lead.Id)));
        await Assert.ThrowsAsync<NotFoundException>(() => f.Deals.MoveAsync(f.Company.Id, deal.Id, new MoveDealRequest("nope")));
    }

    [Fact]
    public async Task LegacyUpdateStage_StillWorks_AndRecordsHistory()
    {
        using var f = Setup();
        await DefaultAsync(f);
        var deal = await NewDeal(f);

        var moved = await f.Deals.UpdateStageAsync(f.Company.Id, deal.Id, new UpdateDealStageRequest(DealStage.Negotiation));

        Assert.Equal("Negotiation", moved.Stage);
        Assert.Equal("Negotiation", moved.StageName);
        Assert.Equal(75, moved.Probability);
        Assert.Equal(2, (await f.Deals.GetStageHistoryAsync(f.Company.Id, deal.Id)).Count);
    }

    [Fact]
    public async Task LegacyUpdateStage_AttachesADealThatHasNoPipelineYet()
    {
        using var f = Setup();
        var bare = new Deal { CompanyId = f.Company.Id, ContactId = f.Contact.Id, Title = "bare", Stage = DealStage.Qualified };
        f.Db.Context.Deals.Add(bare);
        f.Db.Context.SaveChanges();

        var moved = await f.Deals.UpdateStageAsync(f.Company.Id, bare.Id, new UpdateDealStageRequest(DealStage.Won));

        Assert.NotNull(moved.PipelineId);
        Assert.Equal("Won", moved.StageName);
    }

    // ---- pipeline CRUD ----

    [Fact]
    public async Task CreatePipeline_GetsNewWonLostStages_AndRejectsDuplicateNames()
    {
        using var f = Setup();
        var p = await f.Pipelines.CreateAsync(f.Company.Id, new CreatePipelineRequest("Retail"));

        Assert.False(p.IsDefault);
        Assert.Equal(["New", "Won", "Lost"], p.Stages.Select(s => s.Name));
        await Assert.ThrowsAsync<ConflictException>(() => f.Pipelines.CreateAsync(f.Company.Id, new CreatePipelineRequest("retail")));
    }

    [Fact]
    public async Task CreatePipeline_CanCopyStagesFromAnother()
    {
        using var f = Setup();
        var (source, _, _, _, _) = await DefaultAsync(f);

        var copy = await f.Pipelines.CreateAsync(f.Company.Id, new CreatePipelineRequest("Copy", source.Id));

        Assert.Equal(source.Stages.Select(s => s.Name), copy.Stages.Select(s => s.Name));
        Assert.DoesNotContain(copy.Stages, s => source.Stages.Any(o => o.Id == s.Id));
    }

    [Fact]
    public async Task MakingAnotherPipelineDefault_ClearsTheOldDefault_AndTheDefaultCannotBeUnset()
    {
        using var f = Setup();
        var (first, _, _, _, _) = await DefaultAsync(f);
        var second = await f.Pipelines.CreateAsync(f.Company.Id, new CreatePipelineRequest("Second"));

        await f.Pipelines.UpdateAsync(f.Company.Id, second.Id, new UpdatePipelineRequest(null, true));

        var all = await f.Pipelines.ListAsync(f.Company.Id);
        Assert.Equal(second.Id, Assert.Single(all, p => p.IsDefault).Id);
        await Assert.ThrowsAsync<ValidationAppException>(() => f.Pipelines.UpdateAsync(f.Company.Id, second.Id, new UpdatePipelineRequest(null, false)));
        _ = first;
    }

    [Fact]
    public async Task DeletePipeline_RefusesTheDefault_AndNeedsATargetWhileDealsRemain()
    {
        using var f = Setup();
        var (first, _, _, _, _) = await DefaultAsync(f);
        var second = await f.Pipelines.CreateAsync(f.Company.Id, new CreatePipelineRequest("Second"));
        await NewDeal(f, stageId: second.Stages[0].Id);

        await Assert.ThrowsAsync<ConflictException>(() => f.Pipelines.DeleteAsync(f.Company.Id, first.Id, null));
        await Assert.ThrowsAsync<ConflictException>(() => f.Pipelines.DeleteAsync(f.Company.Id, second.Id, null));
        await Assert.ThrowsAsync<ValidationAppException>(() => f.Pipelines.DeleteAsync(f.Company.Id, second.Id, second.Stages[1].Id));

        await f.Pipelines.DeleteAsync(f.Company.Id, second.Id, first.Stages[0].Id);

        Assert.Single(await f.Pipelines.ListAsync(f.Company.Id));
        var deal = await f.Db.Context.Deals.Include(d => d.PipelineStage).SingleAsync();
        Assert.Equal(first.Id, deal.PipelineId);
        Assert.Equal("Lead", deal.PipelineStage!.Name);
    }

    // ---- stage CRUD ----

    [Fact]
    public async Task CreateStage_InsertsAtThePosition_AndRenumbers()
    {
        using var f = Setup();
        var (p, _, _, _, _) = await DefaultAsync(f);

        var updated = await f.Pipelines.CreateStageAsync(f.Company.Id, p.Id, new CreatePipelineStageRequest("Demo", PipelineStageType.Open, 40, "#112233", 2));

        Assert.Equal(["Lead", "Qualified", "Demo", "Proposal", "Negotiation", "Won", "Lost"], updated.Stages.Select(s => s.Name));
        Assert.Equal([0, 1, 2, 3, 4, 5, 6], updated.Stages.Select(s => s.Order));
        Assert.Equal("#112233", updated.Stages[2].Color);
        Assert.Equal(40, updated.Stages[2].DefaultProbability);
    }

    [Fact]
    public async Task CreateStage_RejectsADuplicateName()
    {
        using var f = Setup();
        var (p, _, _, _, _) = await DefaultAsync(f);
        await Assert.ThrowsAsync<ConflictException>(() => f.Pipelines.CreateStageAsync(f.Company.Id, p.Id, new CreatePipelineStageRequest(" lead ")));
    }

    [Fact]
    public async Task UpdateStage_ChangesNameColorProbability()
    {
        using var f = Setup();
        var (p, _, qualified, _, _) = await DefaultAsync(f);

        var updated = await f.Pipelines.UpdateStageAsync(f.Company.Id, p.Id, qualified.Id, new UpdatePipelineStageRequest("Warm", null, 30, "#abcdef"));

        var s = updated.Stages.Single(x => x.Id == qualified.Id);
        Assert.Equal(("Warm", 30, "#abcdef"), (s.Name, s.DefaultProbability, s.Color));
    }

    [Fact]
    public async Task UpdateStage_CannotRemoveTheLastWonOrLostStage()
    {
        using var f = Setup();
        var (p, _, _, won, lost) = await DefaultAsync(f);

        await Assert.ThrowsAsync<ConflictException>(() => f.Pipelines.UpdateStageAsync(f.Company.Id, p.Id, won.Id, new UpdatePipelineStageRequest(null, PipelineStageType.Open, null, null)));
        await Assert.ThrowsAsync<ConflictException>(() => f.Pipelines.UpdateStageAsync(f.Company.Id, p.Id, lost.Id, new UpdatePipelineStageRequest(null, PipelineStageType.Won, null, null)));
    }

    [Fact]
    public async Task DeleteStage_WithDeals_NeedsATarget_ThenMovesThemAndKeepsHistory()
    {
        using var f = Setup();
        var (p, lead, qualified, _, _) = await DefaultAsync(f);
        var deal = await NewDeal(f);

        await Assert.ThrowsAsync<ConflictException>(() => f.Pipelines.DeleteStageAsync(f.Company.Id, p.Id, lead.Id, null));
        await Assert.ThrowsAsync<ValidationAppException>(() => f.Pipelines.DeleteStageAsync(f.Company.Id, p.Id, lead.Id, lead.Id));

        var updated = await f.Pipelines.DeleteStageAsync(f.Company.Id, p.Id, lead.Id, qualified.Id);

        Assert.DoesNotContain(updated.Stages, s => s.Id == lead.Id);
        Assert.Equal([0, 1, 2, 3, 4], updated.Stages.Select(s => s.Order));
        var reloaded = await f.Deals.GetAsync(f.Company.Id, deal.Id);
        Assert.Equal(qualified.Id, reloaded.StageId);
        var history = await f.Deals.GetStageHistoryAsync(f.Company.Id, deal.Id);
        Assert.Equal(2, history.Count);
        Assert.Equal("Lead", history[0].FromStageName); // snapshot survives the stage being deleted
    }

    [Fact]
    public async Task DeleteStage_CannotDeleteTheLastOpenWonOrLostStage()
    {
        using var f = Setup();
        var p = await f.Pipelines.CreateAsync(f.Company.Id, new CreatePipelineRequest("Small"));

        foreach (var stage in p.Stages)
        {
            await Assert.ThrowsAsync<ConflictException>(() => f.Pipelines.DeleteStageAsync(f.Company.Id, p.Id, stage.Id, null));
        }
    }

    [Fact]
    public async Task ReorderStages_AppliesTheOrder_AndRejectsIncompleteLists()
    {
        using var f = Setup();
        var (p, _, _, _, _) = await DefaultAsync(f);
        var ids = p.Stages.Select(s => s.Id).ToList();

        var reversedOpen = new List<string> { ids[3], ids[2], ids[1], ids[0], ids[4], ids[5] };
        var updated = await f.Pipelines.ReorderStagesAsync(f.Company.Id, p.Id, new ReorderPipelineStagesRequest(reversedOpen));

        Assert.Equal(["Negotiation", "Proposal", "Qualified", "Lead", "Won", "Lost"], updated.Stages.Select(s => s.Name));
        await Assert.ThrowsAsync<ValidationAppException>(() => f.Pipelines.ReorderStagesAsync(f.Company.Id, p.Id, new ReorderPipelineStagesRequest(ids.Take(5).ToList())));
        await Assert.ThrowsAsync<ValidationAppException>(() => f.Pipelines.ReorderStagesAsync(f.Company.Id, p.Id, new ReorderPipelineStagesRequest(ids.Take(5).Append(ids[0]).ToList())));
    }

    [Fact]
    public async Task Reorder_KeepsTheLegacyDealStageOfBuiltInStages_AndFirstCustomOpenStageReportsAsLead()
    {
        using var f = Setup();
        var (p, _, _, _, _) = await DefaultAsync(f);
        var custom = await f.Pipelines.CreateStageAsync(f.Company.Id, p.Id, new CreatePipelineStageRequest("Cold", PipelineStageType.Open, 5, null, 0));
        var coldId = custom.Stages[0].Id;

        var deal = await f.Deals.MoveAsync(f.Company.Id, (await NewDeal(f)).Id, new MoveDealRequest(coldId));

        Assert.Equal("Cold", deal.StageName);
        Assert.Equal("Lead", deal.Stage);
    }

    [Fact]
    public async Task ListDeals_CanFilterByPipelineAndStage()
    {
        using var f = Setup();
        var (p, lead, qualified, _, _) = await DefaultAsync(f);
        var other = await f.Pipelines.CreateAsync(f.Company.Id, new CreatePipelineRequest("Other"));
        await NewDeal(f, "a");
        var b = await NewDeal(f, "b");
        await f.Deals.MoveAsync(f.Company.Id, b.Id, new MoveDealRequest(qualified.Id));
        await NewDeal(f, "c", stageId: other.Stages[0].Id);

        var inDefault = await f.Deals.ListAsync(f.Company.Id, new QueryDealsRequest(null, null, PipelineId: p.Id));
        var inLead = await f.Deals.ListAsync(f.Company.Id, new QueryDealsRequest(null, null, StageId: lead.Id));
        var inOther = await f.Deals.ListAsync(f.Company.Id, new QueryDealsRequest(null, null, PipelineId: other.Id));

        Assert.Equal(2, inDefault.Count);
        Assert.Equal("a", Assert.Single(inLead).Title);
        Assert.Equal("c", Assert.Single(inOther).Title);
    }
}
