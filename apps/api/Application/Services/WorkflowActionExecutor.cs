using System.Globalization;
using System.Text.Json;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.ViewModels.Email;
using BusinessOS.Application.ViewModels.WhatsApp;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

public class WorkflowActionExecutor(
    IAppDbContext db,
    INotificationService notifications,
    IEmailService emailService,
    IWhatsAppService whatsAppService) : IWorkflowActionExecutor
{
    public Task<string?> ExecuteAsync(string companyId, string workflowCreatedByUserId, WorkflowAction action, object? record, IReadOnlyDictionary<string, string?> fieldValues, CancellationToken cancellationToken = default)
    {
        var config = ParseConfig(action.ConfigJson);

        return action.Type switch
        {
            WorkflowActionType.SendNotification => ExecuteSendNotificationAsync(companyId, config, fieldValues, cancellationToken),
            WorkflowActionType.SendEmail => ExecuteSendEmailAsync(companyId, workflowCreatedByUserId, config, fieldValues, cancellationToken),
            WorkflowActionType.SendWhatsAppMessage => ExecuteSendWhatsAppAsync(companyId, config, fieldValues, cancellationToken),
            WorkflowActionType.CreateTask => ExecuteCreateTaskAsync(companyId, workflowCreatedByUserId, record, config, fieldValues, cancellationToken),
            WorkflowActionType.CreateDeal => ExecuteCreateDealAsync(companyId, workflowCreatedByUserId, record, config, fieldValues, cancellationToken),
            WorkflowActionType.UpdateField => ExecuteUpdateField(record, config),
            WorkflowActionType.AssignOwner => ExecuteAssignOwner(record, fieldValues, config),
            _ => throw new InvalidOperationException($"Unsupported action type {action.Type}"),
        };
    }

    private async Task<string?> ExecuteSendNotificationAsync(string companyId, Dictionary<string, string?> config, IReadOnlyDictionary<string, string?> fieldValues, CancellationToken cancellationToken)
    {
        var userId = ResolveUserId(config.GetValueOrDefault("userId"), fieldValues)
            ?? throw new InvalidOperationException("SendNotification action has no resolvable recipient user id");

        // The type only picks the icon in the bell; an automation without one reads as a lead/record update.
        if (!Enum.TryParse<NotificationType>(config.GetValueOrDefault("type"), true, out var type))
        {
            type = NotificationType.LeadAssigned;
        }

        var title = TemplateResolver.Resolve(config.GetValueOrDefault("title") ?? "Automation notification", fieldValues);
        var body = TemplateResolver.Resolve(config.GetValueOrDefault("body") ?? string.Empty, fieldValues);

        await notifications.NotifyAsync(companyId, userId, type, title, body, cancellationToken: cancellationToken);
        return JsonSerializer.Serialize(new { userId, title });
    }

    private async Task<string?> ExecuteSendEmailAsync(string companyId, string workflowCreatedByUserId, Dictionary<string, string?> config, IReadOnlyDictionary<string, string?> fieldValues, CancellationToken cancellationToken)
    {
        var contactId = ResolveContactId(fieldValues)
            ?? throw new InvalidOperationException("SendEmail action could not resolve a contact for this record");

        var subject = TemplateResolver.Resolve(config.GetValueOrDefault("subject") ?? string.Empty, fieldValues);
        var body = TemplateResolver.Resolve(config.GetValueOrDefault("body") ?? string.Empty, fieldValues);

        // No natural "acting user" exists for an automated send - the workflow's creator
        // is used as the sending mailbox, matching who set the automation up.
        await emailService.SendAsync(companyId, workflowCreatedByUserId, new SendEmailRequest(contactId, subject, body), cancellationToken);
        return JsonSerializer.Serialize(new { contactId, subject });
    }

    private async Task<string?> ExecuteSendWhatsAppAsync(string companyId, Dictionary<string, string?> config, IReadOnlyDictionary<string, string?> fieldValues, CancellationToken cancellationToken)
    {
        var contactId = ResolveContactId(fieldValues)
            ?? throw new InvalidOperationException("SendWhatsAppMessage action could not resolve a contact for this record");

        var message = TemplateResolver.Resolve(config.GetValueOrDefault("message") ?? string.Empty, fieldValues);

        await whatsAppService.SendAsync(companyId, new SendWhatsAppRequest(contactId, message), cancellationToken);
        return JsonSerializer.Serialize(new { contactId });
    }

    // The task lands on the record it came from (a deal robot puts it on the deal and its client), so it
    // shows up as the deal's next step. dueInDays/dueTime set the deadline in the company's own time zone.
    private async Task<string?> ExecuteCreateTaskAsync(string companyId, string workflowCreatedByUserId, object? record, Dictionary<string, string?> config, IReadOnlyDictionary<string, string?> fieldValues, CancellationToken cancellationToken)
    {
        var title = TemplateResolver.Resolve(config.GetValueOrDefault("title") ?? "Automated task", fieldValues);
        var description = config.GetValueOrDefault("description") is { Length: > 0 } d ? TemplateResolver.Resolve(d, fieldValues) : null;
        var assignToRaw = config.GetValueOrDefault("assignTo");
        var assignedTo = assignToRaw == "recordOwner" ? ResolveOwnerId(fieldValues) ?? workflowCreatedByUserId : assignToRaw;

        var task = new TaskItem { CompanyId = companyId, Title = title, Description = description, AssignedTo = assignedTo };
        if (Enum.TryParse<TaskPriority>(config.GetValueOrDefault("priority"), true, out var priority))
        {
            task.Priority = priority;
        }

        if (int.TryParse(config.GetValueOrDefault("dueInDays"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) && days >= 0)
        {
            task.DueDate = await DueAtAsync(companyId, days, config.GetValueOrDefault("dueTime"), cancellationToken);
        }

        switch (record)
        {
            case Deal deal:
                task.DealId = deal.Id;
                task.ContactId = deal.ContactId;
                break;
            case Contact contact:
                task.ContactId = contact.Id;
                break;
            default:
                task.DealId = fieldValues.GetValueOrDefault("DealId") is { Length: > 0 } dealId ? dealId : null;
                task.ContactId = fieldValues.GetValueOrDefault("ContactId") is { Length: > 0 } contactId ? contactId : null;
                break;
        }

        db.Tasks.Add(task);
        return JsonSerializer.Serialize(new { taskId = task.Id, dueDate = task.DueDate });
    }

    // Repeat sale: a new deal for the same client and owner, on the first open stage of the chosen (or
    // the same) pipeline, optionally with the same products, plus a follow-up task N days out so the
    // manager is reminded to call when the client is due to reorder.
    private async Task<string?> ExecuteCreateDealAsync(string companyId, string workflowCreatedByUserId, object? record, Dictionary<string, string?> config, IReadOnlyDictionary<string, string?> fieldValues, CancellationToken cancellationToken)
    {
        if (record is not Deal source)
        {
            throw new InvalidOperationException("CreateDeal works on deals only - this workflow's record is not a deal");
        }

        var pipelineId = config.GetValueOrDefault("pipelineId") is { Length: > 0 } pid ? pid : source.PipelineId;
        var pipeline = pipelineId is null
            ? await PipelineSupport.EnsureDefaultAsync(db, companyId, cancellationToken)
            : await PipelineSupport.GetPipelineAsync(db, pipelineId, cancellationToken);
        var stageId = config.GetValueOrDefault("stageId");
        var stage = (stageId is { Length: > 0 } ? pipeline.Stages.FirstOrDefault(s => s.Id == stageId) : null)
            ?? PipelineSupport.Ordered(pipeline).FirstOrDefault(s => s.Type == PipelineStageType.Open)
            ?? throw new InvalidOperationException("The pipeline has no open stage for the new deal");

        var titleTemplate = config.GetValueOrDefault("title") is { Length: > 0 } t ? t : "{{deal.Title}}";
        var deal = new Deal
        {
            CompanyId = companyId,
            ContactId = source.ContactId,
            Title = TemplateResolver.Resolve(titleTemplate, fieldValues),
            Currency = source.Currency,
            OwnerId = source.OwnerId,
        };
        PipelineSupport.MoveDeal(db, deal, pipeline, stage, null, null);

        if (config.GetValueOrDefault("copyProducts") != "false")
        {
            var rows = await db.DealProductRows.Where(r => r.DealId == source.Id).OrderBy(r => r.SortOrder).ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                var copy = LineItems.CopyTo<DealProductRow>(row);
                copy.DealId = deal.Id;
                deal.ProductRows.Add(copy);
            }

            deal.Value = rows.Count > 0 ? LineItems.Totals(rows).Total : source.Value;
        }

        db.Deals.Add(deal);

        string? taskId = null;
        if (int.TryParse(config.GetValueOrDefault("followUpInDays"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) && days >= 0)
        {
            var due = await DueAtAsync(companyId, days, config.GetValueOrDefault("dueTime"), cancellationToken);
            deal.ExpectedCloseDate = due;
            var task = new TaskItem
            {
                CompanyId = companyId,
                Title = TemplateResolver.Resolve(config.GetValueOrDefault("taskTitle") is { Length: > 0 } tt ? tt : "Call the client about a repeat order", fieldValues),
                AssignedTo = deal.OwnerId ?? workflowCreatedByUserId,
                DueDate = due,
                DealId = deal.Id,
                ContactId = deal.ContactId,
            };
            db.Tasks.Add(task);
            taskId = task.Id;
        }

        return JsonSerializer.Serialize(new { dealId = deal.Id, taskId });
    }

    // N days from today at the given local time (default 10:00) in the company time zone; a time that has
    // already passed today becomes an hour from now so the task is never born overdue.
    private async Task<DateTime> DueAtAsync(string companyId, int days, string? time, CancellationToken cancellationToken)
    {
        var zone = await DealNextSteps.CompanyZoneAsync(db, companyId, cancellationToken);
        var nowUtc = DateTime.UtcNow;
        var today = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone).Date;
        var at = TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : new TimeOnly(10, 0);
        var local = DateTime.SpecifyKind(today.AddDays(days) + at.ToTimeSpan(), DateTimeKind.Unspecified);
        var due = TimeZoneInfo.ConvertTimeToUtc(local, zone);
        return due <= nowUtc ? nowUtc.AddHours(1) : due;
    }

    private static Task<string?> ExecuteUpdateField(object? record, Dictionary<string, string?> config)
    {
        if (record is null)
        {
            throw new InvalidOperationException("UpdateField requires a triggering record - this workflow's trigger has none");
        }

        var field = config.GetValueOrDefault("field")
            ?? throw new InvalidOperationException("UpdateField action config.field is required");
        var value = config.GetValueOrDefault("value");

        SetProperty(record, field, value);
        return Task.FromResult<string?>(JsonSerializer.Serialize(new { field, value }));
    }

    // Fixed-user assignment only for this MVP pass - round-robin/team-based rules are not
    // implemented (flagged as a known simplification, not silently dropped).
    private static Task<string?> ExecuteAssignOwner(object? record, IReadOnlyDictionary<string, string?> fieldValues, Dictionary<string, string?> config)
    {
        if (record is null)
        {
            throw new InvalidOperationException("AssignOwner requires a triggering record - this workflow's trigger has none");
        }

        var userId = config.GetValueOrDefault("userId")
            ?? throw new InvalidOperationException("AssignOwner action config.userId is required (fixed-user assignment only)");

        var ownerProperty = record.GetType().GetProperty("OwnerId") ?? record.GetType().GetProperty("AssignedTo")
            ?? throw new InvalidOperationException($"{record.GetType().Name} has no owner/assignee property to set");

        ownerProperty.SetValue(record, userId);
        return Task.FromResult<string?>(JsonSerializer.Serialize(new { property = ownerProperty.Name, userId }));
    }

    private static void SetProperty(object record, string propertyName, string? rawValue)
    {
        var property = record.GetType().GetProperty(propertyName)
            ?? throw new InvalidOperationException($"{record.GetType().Name} has no property named '{propertyName}'");

        if (rawValue is null)
        {
            property.SetValue(record, null);
            return;
        }

        var targetType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;

        object converted = targetType switch
        {
            _ when targetType.IsEnum => Enum.Parse(targetType, rawValue, ignoreCase: true),
            _ when targetType == typeof(DateTime) => DateTime.Parse(rawValue),
            _ => Convert.ChangeType(rawValue, targetType),
        };

        property.SetValue(record, converted);
    }

    private static string? ResolveUserId(string? configValue, IReadOnlyDictionary<string, string?> fieldValues) =>
        configValue == "recordOwner" ? ResolveOwnerId(fieldValues) : configValue;

    private static string? ResolveOwnerId(IReadOnlyDictionary<string, string?> fieldValues) =>
        fieldValues.GetValueOrDefault("OwnerId") ?? fieldValues.GetValueOrDefault("AssignedTo");

    // "ContactId" key presence (not just value) distinguishes "Deal/TaskItem with no
    // linked contact" (key present, null value -> genuinely unresolvable) from "the
    // record IS a Contact" (key absent -> fall back to its own Id).
    private static string? ResolveContactId(IReadOnlyDictionary<string, string?> fieldValues) =>
        fieldValues.ContainsKey("ContactId") ? fieldValues.GetValueOrDefault("ContactId") : fieldValues.GetValueOrDefault("Id");

    private static Dictionary<string, string?> ParseConfig(string configJson)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string?>>(configJson) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
