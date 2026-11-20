using System.Text.Json;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Automation;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

/// <summary>
/// Stage robots are ordinary workflows whose trigger is "a deal enters stage X"
/// (RecordStatusChanged on Deal.StageId). This lists them per stage of one pipeline, with their last run,
/// so the deals board can show them as columns; they are created and edited through the workflows API.
/// </summary>
public class StageRobotsService(IAppDbContext db)
{
    public const string StageField = "StageId";

    public async Task<IReadOnlyList<StageRobotDto>> ListAsync(string companyId, string pipelineId, CancellationToken ct = default)
    {
        if (!await db.Pipelines.AnyAsync(p => p.Id == pipelineId, ct))
        {
            throw new NotFoundException("Pipeline not found");
        }

        var stageIds = (await db.PipelineStages.Where(s => s.PipelineId == pipelineId).Select(s => s.Id).ToListAsync(ct)).ToHashSet();

        var triggers = await db.WorkflowTriggers
            .Include(t => t.Workflow).ThenInclude(w => w.Actions)
            .Where(t => t.CompanyId == companyId && t.Type == WorkflowTriggerType.RecordStatusChanged)
            .ToListAsync(ct);

        var robots = triggers
            .Select(t => (Trigger: t, StageId: StageOf(t.ConfigJson)))
            .Where(x => x.StageId is not null && stageIds.Contains(x.StageId))
            .ToList();
        if (robots.Count == 0)
        {
            return [];
        }

        var ids = robots.Select(r => r.Trigger.WorkflowId).ToList();
        var since = DateTime.UtcNow.AddDays(-30);
        var runs = await db.WorkflowExecutions
            .Where(e => ids.Contains(e.WorkflowId) && e.StartedAt >= since)
            .Select(e => new { e.WorkflowId, e.StartedAt, e.Status })
            .ToListAsync(ct);
        var runsByWorkflow = runs.GroupBy(r => r.WorkflowId).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.StartedAt).ToList());

        return robots
            .OrderBy(r => r.Trigger.Workflow.CreatedAt)
            .Select(r =>
            {
                var w = r.Trigger.Workflow;
                var own = runsByWorkflow.GetValueOrDefault(w.Id) ?? [];
                var last = own.FirstOrDefault();
                return new StageRobotDto(
                    w.Id, r.StageId!, w.Name, w.IsActive,
                    w.Actions.OrderBy(a => a.OrderIndex).Select(a => new WorkflowActionDto(a.Id, a.Type, a.ConfigJson, a.OrderIndex)).ToList(),
                    w.CreatedAt, own.Count, last?.StartedAt, last?.Status);
            })
            .ToList();
    }

    // "Deal enters stage X": entityType Deal, field StageId, a target stage and no "from" restriction.
    internal static string? StageOf(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(configJson);
            var root = doc.RootElement;
            string? Str(string name) =>
                root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

            return string.Equals(Str("entityType"), nameof(Deal), StringComparison.OrdinalIgnoreCase)
                && string.Equals(Str("field"), StageField, StringComparison.OrdinalIgnoreCase)
                && Str("fromStatus") is null
                ? Str("toStatus")
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
