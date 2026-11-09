using BusinessOS.Domain.Enums;
using BusinessOS.Domain.Interfaces;

namespace BusinessOS.Domain.Entities;

// A company can run several sales pipelines. Exactly one is the default (new deals land there
// when the caller names no pipeline).
public class Pipeline : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public Company Company { get; set; } = null!;
    public string Name { get; set; } = string.Empty;
    public bool IsDefault { get; set; }
    public int Order { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public ICollection<PipelineStage> Stages { get; set; } = new List<PipelineStage>();
}

public class PipelineStage : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public string PipelineId { get; set; } = string.Empty;
    public Pipeline Pipeline { get; set; } = null!;
    public string Name { get; set; } = string.Empty;
    public int Order { get; set; }
    public int DefaultProbability { get; set; }
    public string Color { get; set; } = "#94a3b8";
    public PipelineStageType Type { get; set; } = PipelineStageType.Open;

    // The pre-pipelines DealStage this stage stands for. Deal.Stage stays populated (reports, AI
    // and the old API still read it); it is derived from this value, or from Type for custom stages.
    public DealStage? LegacyStage { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

// Append-only record of a deal moving between stages. Stage names are snapshotted so history
// stays readable after a stage is renamed or deleted, hence no FK to PipelineStage.
public class DealStageHistory : ITenantScoped
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CompanyId { get; set; } = string.Empty;
    public string DealId { get; set; } = string.Empty;
    public Deal Deal { get; set; } = null!;
    public string? FromStageId { get; set; }
    public string? FromStageName { get; set; }
    public string ToStageId { get; set; } = string.Empty;
    public string ToStageName { get; set; } = string.Empty;
    public string? ChangedById { get; set; }
    public User? ChangedBy { get; set; }
    public string? LostReason { get; set; }
    public DateTime ChangedAt { get; set; } = DateTime.UtcNow;
}
