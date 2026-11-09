using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

// Shared by DealsService and PipelinesService: default-pipeline lookup, legacy DealStage mapping
// and the single place a deal is put on a stage.
internal static class PipelineSupport
{
    public const int MaxLostReasonLength = 500;

    // Every company has a default pipeline from registration / the migration backfill; this
    // covers companies created by any other path (and test data) by creating it on first use.
    public static async Task<Pipeline> EnsureDefaultAsync(IAppDbContext db, string companyId, CancellationToken ct)
    {
        var pipeline = await db.Pipelines.Include(p => p.Stages)
            .Where(p => p.CompanyId == companyId)
            .OrderByDescending(p => p.IsDefault).ThenBy(p => p.Order).ThenBy(p => p.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (pipeline is not null)
        {
            if (!pipeline.IsDefault)
            {
                pipeline.IsDefault = true;
                await db.SaveChangesAsync(ct);
            }

            return pipeline;
        }

        pipeline = DefaultPipeline.Create(companyId);
        db.Pipelines.Add(pipeline);
        await db.SaveChangesAsync(ct);
        return pipeline;
    }

    public static async Task<Pipeline> GetPipelineAsync(IAppDbContext db, string pipelineId, CancellationToken ct) =>
        await db.Pipelines.Include(p => p.Stages).SingleOrDefaultAsync(p => p.Id == pipelineId, ct)
            ?? throw new NotFoundException("Pipeline not found");

    public static IReadOnlyList<PipelineStage> Ordered(Pipeline pipeline) =>
        pipeline.Stages.OrderBy(s => s.Order).ThenBy(s => s.CreatedAt).ToList();

    // Maps an old-style DealStage onto a stage of the given pipeline: the stage that carries it as
    // LegacyStage, else the first stage of the matching type (Won/Lost), else (Lead) the first open stage.
    public static PipelineStage? FindByLegacy(Pipeline pipeline, DealStage legacy)
    {
        var ordered = Ordered(pipeline);
        return ordered.FirstOrDefault(s => s.LegacyStage == legacy)
            ?? legacy switch
            {
                DealStage.Won => ordered.FirstOrDefault(s => s.Type == PipelineStageType.Won),
                DealStage.Lost => ordered.FirstOrDefault(s => s.Type == PipelineStageType.Lost),
                DealStage.Lead => ordered.FirstOrDefault(s => s.Type == PipelineStageType.Open),
                _ => null,
            };
    }

    public static DealStage LegacyOf(Pipeline pipeline, PipelineStage stage)
    {
        var firstOpen = Ordered(pipeline).FirstOrDefault(s => s.Type == PipelineStageType.Open);
        return DefaultPipeline.ToLegacy(stage, firstOpen?.Id == stage.Id);
    }

    // Puts the deal on the stage: pipeline, stage, legacy Deal.Stage, probability, lost reason.
    // Writes the history row. Returns false when the deal was already there (nothing changes).
    public static bool MoveDeal(IAppDbContext db, Deal deal, Pipeline pipeline, PipelineStage stage, string? userId, string? lostReason)
    {
        var fromId = deal.StageId;
        if (fromId == stage.Id)
        {
            return false;
        }

        var fromName = deal.PipelineStage?.Name; // callers load the deal with Include(d => d.PipelineStage)

        deal.PipelineId = pipeline.Id;
        deal.StageId = stage.Id;
        deal.PipelineStage = stage;
        deal.Pipeline = pipeline;
        deal.Stage = LegacyOf(pipeline, stage);
        deal.Probability = stage.Type switch
        {
            PipelineStageType.Won => 100,
            PipelineStageType.Lost => 0,
            _ => stage.DefaultProbability,
        };
        deal.LostReason = stage.Type == PipelineStageType.Lost ? lostReason?.Trim() : null;
        deal.UpdatedAt = DateTime.UtcNow;

        db.DealStageHistory.Add(new DealStageHistory
        {
            CompanyId = deal.CompanyId,
            DealId = deal.Id,
            FromStageId = fromId,
            FromStageName = fromName,
            ToStageId = stage.Id,
            ToStageName = stage.Name,
            ChangedById = userId,
            LostReason = deal.LostReason,
        });
        return true;
    }

    public static string? NormalizeLostReason(PipelineStage stage, string? lostReason, bool required)
    {
        if (stage.Type != PipelineStageType.Lost)
        {
            return null;
        }

        var reason = lostReason?.Trim();
        if (required && string.IsNullOrEmpty(reason))
        {
            throw new ValidationAppException(["A lost reason is required when moving a deal to a Lost stage"]);
        }

        if (reason is { Length: > MaxLostReasonLength })
        {
            throw new ValidationAppException([$"The lost reason is limited to {MaxLostReasonLength} characters"]);
        }

        return string.IsNullOrEmpty(reason) ? null : reason;
    }
}
