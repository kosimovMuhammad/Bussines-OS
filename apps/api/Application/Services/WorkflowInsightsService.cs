using System.Text.Json;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.Constants;
using BusinessOS.Application.ViewModels.Automation;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

// Read-side helpers for the automation page: overview numbers, a dry "test run", and an AI draft.
public class WorkflowInsightsService(IAppDbContext db, IFeatureAccessService featureAccess, IGeminiClient gemini)
{
    public async Task<WorkflowOverviewDto> OverviewAsync(string companyId, CancellationToken ct = default)
    {
        var workflows = await db.Workflows
            .Include(w => w.Trigger)
            .Include(w => w.ConditionGroups).ThenInclude(g => g.Conditions)
            .Include(w => w.Actions)
            .AsSplitQuery()
            .OrderByDescending(w => w.CreatedAt)
            .ToListAsync(ct);

        var now = DateTime.UtcNow;
        var weekAgo = now.AddDays(-7);
        var twoWeeksAgo = now.AddDays(-14);

        var recent = await db.WorkflowExecutions
            .Where(e => e.StartedAt >= twoWeeksAgo && e.Status != ExecutionStatus.Skipped)
            .Select(e => new { e.WorkflowId, e.Status, e.StartedAt })
            .ToListAsync(ct);
        var totals = await db.WorkflowExecutions
            .Where(e => e.Status != ExecutionStatus.Skipped)
            .GroupBy(e => e.WorkflowId)
            .Select(g => new { WorkflowId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.WorkflowId, g => g.Count, ct);

        var creatorIds = workflows.Select(w => w.CreatedBy).Distinct().ToList();
        var creators = await db.Users.Where(u => creatorIds.Contains(u.Id)).Select(u => new { u.Id, u.Name }).ToDictionaryAsync(u => u.Id, u => u.Name, ct);

        var items = new List<WorkflowOverviewItemDto>();
        foreach (var w in workflows)
        {
            var last = await db.WorkflowExecutions
                .Where(e => e.WorkflowId == w.Id)
                .OrderByDescending(e => e.StartedAt)
                .Select(e => new { e.StartedAt, e.Status })
                .FirstOrDefaultAsync(ct);
            var mine = recent.Where(r => r.WorkflowId == w.Id && r.StartedAt >= weekAgo).ToList();

            items.Add(new WorkflowOverviewItemDto(
                w.Id, w.Name, w.Description, w.IsActive, w.CreatedBy, creators.GetValueOrDefault(w.CreatedBy), w.CreatedAt, w.UpdatedAt,
                w.Trigger?.Type, EntityTypeOf(w.Trigger?.ConfigJson), w.Trigger?.CronExpression, w.Trigger?.NextRunAtUtc,
                w.ConditionGroups.Sum(g => g.Conditions.Count),
                w.Actions.OrderBy(a => a.OrderIndex).Select(a => a.Type).ToList(),
                totals.GetValueOrDefault(w.Id), mine.Count, mine.Count(r => IsError(r.Status)), last?.StartedAt, last?.Status));
        }

        var week = recent.Where(r => r.StartedAt >= weekAgo).ToList();
        var stats = new WorkflowOverviewStatsDto(
            workflows.Count(w => w.IsActive),
            workflows.Count,
            week.Count,
            recent.Count - week.Count,
            week.Count == 0 ? null : Math.Round(week.Count(r => r.Status == ExecutionStatus.Success) * 100.0 / week.Count, 1),
            week.Count(r => IsError(r.Status)),
            week.Where(r => IsError(r.Status)).Select(r => r.WorkflowId).Distinct().Count());

        return new WorkflowOverviewDto(stats, items);
    }

    public async Task<WorkflowTestResultDto> TestAsync(string companyId, string workflowId, CancellationToken ct = default)
    {
        var workflow = await db.Workflows
            .Include(w => w.Trigger)
            .Include(w => w.ConditionGroups).ThenInclude(g => g.Conditions)
            .Include(w => w.Actions)
            .AsSplitQuery()
            .SingleOrDefaultAsync(w => w.Id == workflowId, ct)
            ?? throw new NotFoundException("Workflow not found");

        var entityType = CanonicalEntity(EntityTypeOf(workflow.Trigger?.ConfigJson));
        var (recordId, label, record) = entityType is null ? (null, null, null) : await LatestRecordAsync(entityType, ct);
        var values = record is null ? new Dictionary<string, string?>() : WorkflowExecutionService.FlattenEntity(record, entityType!);
        var passed = ConditionTreeEvaluator.Evaluate(workflow.ConditionGroups.ToList(), values);

        var actions = workflow.Actions.OrderBy(a => a.OrderIndex).Select(a =>
        {
            var config = ParseConfig(a.ConfigJson);
            string? Text(string key) => config.GetValueOrDefault(key) is { Length: > 0 } v ? TemplateResolver.Resolve(v, values) : null;
            var hasContact = values.ContainsKey("ContactId") ? !string.IsNullOrEmpty(values["ContactId"]) : values.ContainsKey("Id");

            return a.Type switch
            {
                WorkflowActionType.SendEmail => new WorkflowTestActionDto(a.Type, Text("subject"), hasContact ? null : "no_contact"),
                WorkflowActionType.SendWhatsAppMessage => new WorkflowTestActionDto(a.Type, Text("message"), hasContact ? null : "no_contact"),
                WorkflowActionType.SendNotification => new WorkflowTestActionDto(a.Type, Text("title"),
                    config.GetValueOrDefault("userId") is null ? "missing_user" : null),
                WorkflowActionType.CreateTask => new WorkflowTestActionDto(a.Type, Text("title"), null),
                WorkflowActionType.UpdateField => new WorkflowTestActionDto(a.Type, config.GetValueOrDefault("field"),
                    record is null ? "needs_record" : config.GetValueOrDefault("field") is null ? "missing_field" : null),
                WorkflowActionType.AssignOwner => new WorkflowTestActionDto(a.Type, config.GetValueOrDefault("userId"),
                    record is null ? "needs_record" : config.GetValueOrDefault("userId") is null ? "missing_user" : null),
                WorkflowActionType.CreateDeal => new WorkflowTestActionDto(a.Type, Text("title"), record is Deal ? null : "needs_record"),
                _ => new WorkflowTestActionDto(a.Type, null, null),
            };
        }).ToList();

        return new WorkflowTestResultDto(entityType, recordId, label, passed, actions);
    }

    public async Task<CreateWorkflowRequest> DraftAsync(string companyId, WorkflowAiDraftRequest request, CancellationToken ct = default)
    {
        if (!await featureAccess.HasFeatureAsync(companyId, FeatureKeys.AiFeatures, ct))
        {
            throw new ForbiddenException("AI features are not available on your current plan");
        }

        var prompt = $$$"""
            You configure automations in a CRM. Turn the user's request into ONE workflow as JSON:
            {"name": string, "description": string,
             "trigger": {"type": "RecordCreated"|"RecordUpdated"|"RecordStatusChanged"|"TimeBased", "entityType": "Deal"|"Contact"|"TaskItem"|"Invoice", "cron": "m h dom mon dow" or null},
             "conditions": [{"field": string, "operator": "Equals"|"NotEquals"|"GreaterThan"|"LessThan"|"Contains"|"IsEmpty"|"IsNotEmpty", "value": string}],
             "actions": [{"type": "SendNotification"|"SendEmail"|"SendWhatsAppMessage"|"CreateTask"|"UpdateField"|"AssignOwner", "config": {string: string}}]}
            Fields: Deal(Title, Value, Stage, Probability, OwnerId), Contact(FirstName, Email, Phone, OwnerId), TaskItem(Title, Status, Priority, DueDate), Invoice(Amount, Status, DueDate).
            Deal stages: Lead, Qualified, Proposal, Negotiation, Won, Lost. Invoice statuses: Draft, Sent, Paid, Overdue, Cancelled.
            Action config keys: SendNotification{title, body, userId:"recordOwner"}, SendEmail{subject, body}, SendWhatsAppMessage{message},
            CreateTask{title, description, assignTo:"recordOwner"}, UpdateField{field, value}. Templates may use {{deal.title}}, {{contact.firstName}}, {{invoice.amount}}.
            Schedules are in local time. Write name, description and texts in the user's language. Use at most 5 actions.
            Request: {{{request.Prompt}}}
            """;

        string raw;
        try
        {
            raw = await gemini.GenerateAsync(prompt, jsonMode: true, maxOutputTokens: 1536, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new CodedAppException("ai_unavailable", "The AI could not draft this automation right now.", 503);
        }

        return ParseDraft(raw) ?? throw new CodedAppException("ai_draft_invalid", "The AI could not turn this into an automation. Try describing it differently.", 422);
    }

    public static CreateWorkflowRequest? ParseDraft(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

            if (!root.TryGetProperty("trigger", out var trigger) ||
                !Enum.TryParse<WorkflowTriggerType>(Str(trigger, "type"), true, out var triggerType))
            {
                return null;
            }

            var entityType = CanonicalEntity(Str(trigger, "entityType")) ?? nameof(Deal);
            var cron = triggerType == WorkflowTriggerType.TimeBased ? Str(trigger, "cron") ?? "0 9 * * 1" : null;

            var conditions = new List<CreateConditionRequest>();
            if (root.TryGetProperty("conditions", out var conds) && conds.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in conds.EnumerateArray())
                {
                    if (Str(c, "field") is { Length: > 0 } field && Enum.TryParse<ConditionOperator>(Str(c, "operator"), true, out var op))
                    {
                        conditions.Add(new CreateConditionRequest(field, op, Str(c, "value") ?? (c.TryGetProperty("value", out var v) ? v.ToString() : null)));
                    }
                }
            }

            var actions = new List<CreateWorkflowActionRequest>();
            if (root.TryGetProperty("actions", out var acts) && acts.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in acts.EnumerateArray().Take(5))
                {
                    if (!Enum.TryParse<WorkflowActionType>(Str(a, "type"), true, out var type))
                    {
                        continue;
                    }

                    var config = new Dictionary<string, string>();
                    if (a.TryGetProperty("config", out var cfg) && cfg.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var p in cfg.EnumerateObject())
                        {
                            config[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.ToString();
                        }
                    }

                    actions.Add(new CreateWorkflowActionRequest(type, JsonSerializer.Serialize(config), actions.Count));
                }
            }

            if (actions.Count == 0)
            {
                return null;
            }

            return new CreateWorkflowRequest(
                Str(root, "name") is { Length: > 0 } name ? name : "AI automation",
                Str(root, "description"),
                false,
                new CreateWorkflowTriggerRequest(triggerType, JsonSerializer.Serialize(new { entityType }), cron),
                conditions.Count == 0 ? [] : [new CreateConditionGroupRequest(ConditionLogicOperator.And, conditions, null)],
                actions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsError(ExecutionStatus status) => status is ExecutionStatus.Failed or ExecutionStatus.PartialFailure;

    internal static string? EntityTypeOf(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(configJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("entityType", out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? CanonicalEntity(string? entityType) => entityType?.ToLowerInvariant() switch
    {
        "deal" => nameof(Deal),
        "contact" => nameof(Contact),
        "invoice" => nameof(Invoice),
        "task" or "taskitem" => nameof(TaskItem),
        _ => null,
    };

    private async Task<(string? Id, string? Label, object? Record)> LatestRecordAsync(string entityType, CancellationToken ct)
    {
        switch (entityType)
        {
            case nameof(Deal):
                var deal = await db.Deals.OrderByDescending(d => d.CreatedAt).FirstOrDefaultAsync(ct);
                return (deal?.Id, deal?.Title, deal);
            case nameof(Contact):
                var contact = await db.Contacts.OrderByDescending(c => c.CreatedAt).FirstOrDefaultAsync(ct);
                return (contact?.Id, contact is null ? null : $"{contact.FirstName} {contact.LastName}".Trim(), contact);
            case nameof(Invoice):
                var invoice = await db.Invoices.OrderByDescending(i => i.CreatedAt).FirstOrDefaultAsync(ct);
                return (invoice?.Id, invoice?.InvoiceNumber, invoice);
            default:
                var task = await db.Tasks.OrderByDescending(t => t.CreatedAt).FirstOrDefaultAsync(ct);
                return (task?.Id, task?.Title, task);
        }
    }

    private static Dictionary<string, string?> ParseConfig(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind != JsonValueKind.Object
                ? []
                : doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.ToString());
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

// Text pulled out of a stored run for the history list.
public static class WorkflowRunText
{
    public static (string? EntityType, string? EntityId) Context(string? triggerContextJson)
    {
        if (string.IsNullOrWhiteSpace(triggerContextJson))
        {
            return (null, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(triggerContextJson);
            var root = doc.RootElement;
            string? Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return (Str("entityType"), Str("entityId"));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    public static string? Error(WorkflowExecution e)
    {
        if (e.Status == ExecutionStatus.Skipped && e.TriggerContextJson is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(e.TriggerContextJson);
                if (doc.RootElement.TryGetProperty("skippedReason", out var reason) && reason.ValueKind == JsonValueKind.String)
                {
                    return reason.GetString();
                }
            }
            catch (JsonException)
            {
                // fall through
            }
        }

        var failed = e.Steps.OrderBy(s => s.ExecutedAt).FirstOrDefault(s => s.Status == StepStatus.Failed);
        if (failed?.Error is null)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(failed.Error);
            return doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : failed.Error;
        }
        catch (JsonException)
        {
            return failed.Error;
        }
    }
}
