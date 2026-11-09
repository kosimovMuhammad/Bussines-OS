using BusinessOS.Domain.Enums;

namespace BusinessOS.Domain.Entities;

public static class DefaultPipeline
{
    public const string Name = "Sales";

    // The six stages every company had before pipelines became configurable. Probabilities
    // and colors are the starting values of the new per-stage settings.
    public static readonly (DealStage Legacy, string Name, int Probability, string Color, PipelineStageType Type)[] Stages =
    [
        (DealStage.Lead, "Lead", 10, "#94a3b8", PipelineStageType.Open),
        (DealStage.Qualified, "Qualified", 25, "#3b82f6", PipelineStageType.Open),
        (DealStage.Proposal, "Proposal", 50, "#8b5cf6", PipelineStageType.Open),
        (DealStage.Negotiation, "Negotiation", 75, "#f59e0b", PipelineStageType.Open),
        (DealStage.Won, "Won", 100, "#22c55e", PipelineStageType.Won),
        (DealStage.Lost, "Lost", 0, "#ef4444", PipelineStageType.Lost),
    ];

    public static Pipeline Create(string companyId, string? name = null)
    {
        var pipeline = new Pipeline { CompanyId = companyId, Name = name ?? Name, IsDefault = true };
        for (var i = 0; i < Stages.Length; i++)
        {
            var s = Stages[i];
            pipeline.Stages.Add(new PipelineStage
            {
                CompanyId = companyId, PipelineId = pipeline.Id, Name = s.Name, Order = i,
                DefaultProbability = s.Probability, Color = s.Color, Type = s.Type, LegacyStage = s.Legacy,
            });
        }

        return pipeline;
    }

    // Deal.Stage value for a stage: its own legacy stage, else derived from Type. Custom open
    // stages report as Lead (the first open stage) or Qualified so the old reports keep counting them.
    public static DealStage ToLegacy(PipelineStage stage, bool isFirstOpen) => stage.LegacyStage ?? stage.Type switch
    {
        PipelineStageType.Won => DealStage.Won,
        PipelineStageType.Lost => DealStage.Lost,
        _ => isFirstOpen ? DealStage.Lead : DealStage.Qualified,
    };
}
