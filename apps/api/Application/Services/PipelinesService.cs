using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Deals;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

public interface IPipelinesService
{
    Task<IReadOnlyList<PipelineDto>> ListAsync(string companyId, CancellationToken ct = default);
    Task<PipelineDto> CreateAsync(string companyId, CreatePipelineRequest request, CancellationToken ct = default);
    Task<PipelineDto> UpdateAsync(string companyId, string id, UpdatePipelineRequest request, CancellationToken ct = default);
    Task DeleteAsync(string companyId, string id, string? moveDealsToStageId, CancellationToken ct = default);
    Task<PipelineDto> CreateStageAsync(string companyId, string pipelineId, CreatePipelineStageRequest request, CancellationToken ct = default);
    Task<PipelineDto> UpdateStageAsync(string companyId, string pipelineId, string stageId, UpdatePipelineStageRequest request, CancellationToken ct = default);
    Task<PipelineDto> DeleteStageAsync(string companyId, string pipelineId, string stageId, string? moveDealsToStageId, CancellationToken ct = default);
    Task<PipelineDto> ReorderStagesAsync(string companyId, string pipelineId, ReorderPipelineStagesRequest request, CancellationToken ct = default);
}

public class PipelinesService(IAppDbContext db, ICurrentUserContext? currentUser = null) : IPipelinesService
{
    private const string FallbackColor = "#94a3b8";

    public async Task<IReadOnlyList<PipelineDto>> ListAsync(string companyId, CancellationToken ct = default)
    {
        await PipelineSupport.EnsureDefaultAsync(db, companyId, ct);
        var pipelines = await db.Pipelines.Include(p => p.Stages)
            .Where(p => p.CompanyId == companyId)
            .OrderBy(p => p.Order).ThenBy(p => p.CreatedAt)
            .ToListAsync(ct);
        var counts = await DealCountsAsync(companyId, ct);
        return pipelines.Select(p => ToDto(p, counts)).ToList();
    }

    public async Task<PipelineDto> CreateAsync(string companyId, CreatePipelineRequest request, CancellationToken ct = default)
    {
        var name = request.Name.Trim();
        await EnsureUniqueNameAsync(companyId, name, null, ct);
        await PipelineSupport.EnsureDefaultAsync(db, companyId, ct);

        var nextOrder = (await db.Pipelines.Where(p => p.CompanyId == companyId).MaxAsync(p => (int?)p.Order, ct) ?? -1) + 1;
        var pipeline = new Pipeline { CompanyId = companyId, Name = name, Order = nextOrder };

        if (!string.IsNullOrWhiteSpace(request.CopyStagesFromPipelineId))
        {
            var source = await PipelineSupport.GetPipelineAsync(db, request.CopyStagesFromPipelineId, ct);
            foreach (var s in PipelineSupport.Ordered(source))
            {
                pipeline.Stages.Add(NewStage(companyId, pipeline.Id, s.Name, s.Order, s.DefaultProbability, s.Color, s.Type, s.LegacyStage));
            }
        }
        else
        {
            pipeline.Stages.Add(NewStage(companyId, pipeline.Id, "New", 0, 10, "#3b82f6", PipelineStageType.Open, null));
            pipeline.Stages.Add(NewStage(companyId, pipeline.Id, "Won", 1, 100, "#22c55e", PipelineStageType.Won, null));
            pipeline.Stages.Add(NewStage(companyId, pipeline.Id, "Lost", 2, 0, "#ef4444", PipelineStageType.Lost, null));
        }

        db.Pipelines.Add(pipeline);
        await db.SaveChangesAsync(ct);
        return ToDto(pipeline, new Dictionary<string, int>());
    }

    public async Task<PipelineDto> UpdateAsync(string companyId, string id, UpdatePipelineRequest request, CancellationToken ct = default)
    {
        var pipeline = await PipelineSupport.GetPipelineAsync(db, id, ct);

        if (request.Name is not null)
        {
            var name = request.Name.Trim();
            await EnsureUniqueNameAsync(companyId, name, id, ct);
            pipeline.Name = name;
        }

        if (request.IsDefault == true && !pipeline.IsDefault)
        {
            foreach (var other in await db.Pipelines.Where(p => p.CompanyId == companyId && p.IsDefault).ToListAsync(ct))
            {
                other.IsDefault = false;
            }

            pipeline.IsDefault = true;
        }
        else if (request.IsDefault == false && pipeline.IsDefault)
        {
            throw new ValidationAppException(["A company must always have a default pipeline. Make another pipeline the default instead"]);
        }

        pipeline.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return ToDto(pipeline, await DealCountsAsync(companyId, ct));
    }

    public async Task DeleteAsync(string companyId, string id, string? moveDealsToStageId, CancellationToken ct = default)
    {
        var pipeline = await PipelineSupport.GetPipelineAsync(db, id, ct);
        if (pipeline.IsDefault)
        {
            throw new ConflictException("The default pipeline cannot be deleted. Make another pipeline the default first");
        }

        var deals = await db.Deals.Include(d => d.PipelineStage).Where(d => d.PipelineId == id).ToListAsync(ct);
        if (deals.Count > 0)
        {
            if (string.IsNullOrWhiteSpace(moveDealsToStageId))
            {
                throw new ConflictException($"This pipeline still has {deals.Count} deal(s). Pass moveDealsToStageId to move them to a stage of another pipeline");
            }

            var target = await db.PipelineStages.SingleOrDefaultAsync(s => s.Id == moveDealsToStageId, ct)
                ?? throw new NotFoundException("Target stage not found");
            if (target.PipelineId == id)
            {
                throw new ValidationAppException(["The target stage must belong to a different pipeline"]);
            }

            var targetPipeline = await PipelineSupport.GetPipelineAsync(db, target.PipelineId, ct);
            target = targetPipeline.Stages.Single(s => s.Id == target.Id);
            MoveAll(deals, targetPipeline, target, "Pipeline deleted");
            await db.SaveChangesAsync(ct);
        }

        db.Pipelines.Remove(pipeline);
        await db.SaveChangesAsync(ct);
    }

    public async Task<PipelineDto> CreateStageAsync(string companyId, string pipelineId, CreatePipelineStageRequest request, CancellationToken ct = default)
    {
        var pipeline = await PipelineSupport.GetPipelineAsync(db, pipelineId, ct);
        var ordered = PipelineSupport.Ordered(pipeline).ToList();
        EnsureUniqueStageName(ordered, request.Name.Trim(), null);

        var position = Math.Min(request.Order ?? ordered.Count, ordered.Count);
        var stage = NewStage(companyId, pipelineId, request.Name.Trim(), position, request.DefaultProbability, request.Color ?? FallbackColor, request.Type, null);
        ordered.Insert(position, stage);
        Renumber(ordered);

        pipeline.Stages.Add(stage); // tracked pipeline: the new stage is picked up as Added
        pipeline.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await RecomputeLegacyAsync(pipeline, ct);
        return ToDto(pipeline, await DealCountsAsync(companyId, ct));
    }

    public async Task<PipelineDto> UpdateStageAsync(string companyId, string pipelineId, string stageId, UpdatePipelineStageRequest request, CancellationToken ct = default)
    {
        var pipeline = await PipelineSupport.GetPipelineAsync(db, pipelineId, ct);
        var stage = pipeline.Stages.SingleOrDefault(s => s.Id == stageId) ?? throw new NotFoundException("Stage not found");

        if (request.Name is not null)
        {
            EnsureUniqueStageName(pipeline.Stages, request.Name.Trim(), stageId);
            stage.Name = request.Name.Trim();
        }

        if (request.DefaultProbability is not null) stage.DefaultProbability = request.DefaultProbability.Value;
        if (request.Color is not null) stage.Color = request.Color;

        var typeChanged = request.Type is not null && request.Type != stage.Type;
        if (typeChanged)
        {
            stage.Type = request.Type!.Value;
            stage.LegacyStage = null;
            EnsureRequiredTypesRemain(pipeline);
        }

        pipeline.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        if (typeChanged)
        {
            await ReapplyTypeToDealsAsync(stage, pipeline, ct);
            await RecomputeLegacyAsync(pipeline, ct);
        }

        return ToDto(pipeline, await DealCountsAsync(companyId, ct));
    }

    public async Task<PipelineDto> DeleteStageAsync(string companyId, string pipelineId, string stageId, string? moveDealsToStageId, CancellationToken ct = default)
    {
        var pipeline = await PipelineSupport.GetPipelineAsync(db, pipelineId, ct);
        var stage = pipeline.Stages.SingleOrDefault(s => s.Id == stageId) ?? throw new NotFoundException("Stage not found");

        var remaining = pipeline.Stages.Where(s => s.Id != stageId).ToList();
        EnsureRequiredTypesRemain(remaining);

        var deals = await db.Deals.Include(d => d.PipelineStage).Where(d => d.StageId == stageId).ToListAsync(ct);
        if (deals.Count > 0)
        {
            if (string.IsNullOrWhiteSpace(moveDealsToStageId))
            {
                throw new ConflictException($"This stage still has {deals.Count} deal(s). Pass moveDealsToStageId to move them first");
            }

            var target = remaining.SingleOrDefault(s => s.Id == moveDealsToStageId)
                ?? throw new ValidationAppException(["The target stage must be another stage of the same pipeline"]);
            MoveAll(deals, pipeline, target, "Stage deleted");
            await db.SaveChangesAsync(ct);
        }

        db.PipelineStages.Remove(stage);
        pipeline.Stages.Remove(stage);
        Renumber(PipelineSupport.Ordered(pipeline).ToList());
        pipeline.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await RecomputeLegacyAsync(pipeline, ct);
        return ToDto(pipeline, await DealCountsAsync(companyId, ct));
    }

    public async Task<PipelineDto> ReorderStagesAsync(string companyId, string pipelineId, ReorderPipelineStagesRequest request, CancellationToken ct = default)
    {
        var pipeline = await PipelineSupport.GetPipelineAsync(db, pipelineId, ct);
        var ids = request.StageIds;
        if (ids.Count != pipeline.Stages.Count || ids.Distinct().Count() != ids.Count || pipeline.Stages.Any(s => !ids.Contains(s.Id)))
        {
            throw new ValidationAppException(["stageIds must list every stage of the pipeline exactly once"]);
        }

        for (var i = 0; i < ids.Count; i++)
        {
            pipeline.Stages.Single(s => s.Id == ids[i]).Order = i;
        }

        pipeline.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await RecomputeLegacyAsync(pipeline, ct);
        return ToDto(pipeline, await DealCountsAsync(companyId, ct));
    }

    private void MoveAll(List<Deal> deals, Pipeline targetPipeline, PipelineStage target, string reason)
    {
        foreach (var deal in deals)
        {
            // A forced move is not a "lost" decision by a user, so the reason is the automatic note.
            PipelineSupport.MoveDeal(db, deal, targetPipeline, target, currentUser?.UserId, target.Type == PipelineStageType.Lost ? reason : null);
        }
    }

    // A pipeline must keep at least one open, one won and one lost stage, otherwise deals could
    // never be closed (or opened) in it.
    private static void EnsureRequiredTypesRemain(Pipeline pipeline) => EnsureRequiredTypesRemain(pipeline.Stages);

    private static void EnsureRequiredTypesRemain(IEnumerable<PipelineStage> stages)
    {
        var types = stages.Select(s => s.Type).ToHashSet();
        foreach (var required in new[] { PipelineStageType.Open, PipelineStageType.Won, PipelineStageType.Lost })
        {
            if (!types.Contains(required))
            {
                throw new ConflictException($"A pipeline needs at least one {required} stage");
            }
        }
    }

    // Probability and legacy Deal.Stage follow the stage's type; used after a type change.
    private async Task ReapplyTypeToDealsAsync(PipelineStage stage, Pipeline pipeline, CancellationToken ct)
    {
        var deals = await db.Deals.Where(d => d.StageId == stage.Id).ToListAsync(ct);
        foreach (var deal in deals)
        {
            deal.Probability = stage.Type switch
            {
                PipelineStageType.Won => 100,
                PipelineStageType.Lost => 0,
                _ => deal.Probability,
            };
            if (stage.Type != PipelineStageType.Lost) deal.LostReason = null;
        }

        await db.SaveChangesAsync(ct);
    }

    // Deal.Stage (old enum, read by reports) is derived from the stage; stage order / type changes can
    // alter it, so refresh it for every deal in the pipeline.
    private async Task RecomputeLegacyAsync(Pipeline pipeline, CancellationToken ct)
    {
        foreach (var stage in pipeline.Stages)
        {
            var legacy = PipelineSupport.LegacyOf(pipeline, stage);
            var stageId = stage.Id;
            var deals = await db.Deals.Where(d => d.StageId == stageId && d.Stage != legacy).ToListAsync(ct);
            foreach (var deal in deals)
            {
                deal.Stage = legacy;
            }
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task EnsureUniqueNameAsync(string companyId, string name, string? exceptId, CancellationToken ct)
    {
        var lower = name.ToLower();
        var clash = await db.Pipelines.AnyAsync(p => p.CompanyId == companyId && p.Id != exceptId && p.Name.ToLower() == lower, ct);
        if (clash)
        {
            throw new ConflictException("A pipeline with this name already exists");
        }
    }

    private static void EnsureUniqueStageName(IEnumerable<PipelineStage> stages, string name, string? exceptId)
    {
        if (stages.Any(s => s.Id != exceptId && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ConflictException("A stage with this name already exists in the pipeline");
        }
    }

    private static void Renumber(IList<PipelineStage> ordered)
    {
        for (var i = 0; i < ordered.Count; i++)
        {
            ordered[i].Order = i;
        }
    }

    private static PipelineStage NewStage(string companyId, string pipelineId, string name, int order, int probability, string color, PipelineStageType type, DealStage? legacy) => new()
    {
        CompanyId = companyId, PipelineId = pipelineId, Name = name, Order = order,
        DefaultProbability = probability, Color = color, Type = type, LegacyStage = legacy,
    };

    private async Task<Dictionary<string, int>> DealCountsAsync(string companyId, CancellationToken ct) =>
        await db.Deals.Where(d => d.CompanyId == companyId && d.StageId != null && !d.IsArchived)
            .GroupBy(d => d.StageId!)
            .Select(g => new { StageId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.StageId, g => g.Count, ct);

    private static PipelineDto ToDto(Pipeline p, IReadOnlyDictionary<string, int> counts) => new(
        p.Id, p.Name, p.IsDefault, p.Order,
        PipelineSupport.Ordered(p).Select(s => new PipelineStageDto(
            s.Id, s.PipelineId, s.Name, s.Order, s.DefaultProbability, s.Color, s.Type.ToString(),
            counts.GetValueOrDefault(s.Id))).ToList());
}
