using System.Security.Cryptography;
using System.Text;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Marketing;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

/// <summary>
/// Website lead forms. Managers set them up (fields, which stage the deal lands on, who gets it); visitors
/// submit them through a public key. A submission finds the contact by phone or email (or creates it), tags it,
/// opens a deal, puts a call-back task on it due within the hour and notifies the owner - all in one save.
/// </summary>
public class WebFormsService(IAppDbContext db, ICurrentTenantContext tenant, INotificationService notifications)
{
    private static readonly Role[] Editors = [Role.Owner, Role.Admin, Role.Manager];

    // ---- management ----

    public async Task<IReadOnlyList<WebFormDto>> ListAsync(string companyId, CancellationToken ct = default) =>
        (await db.WebForms.Where(f => f.CompanyId == companyId).OrderByDescending(f => f.CreatedAt).ToListAsync(ct)).Select(ToDto).ToList();

    public async Task<WebFormDto> CreateAsync(string companyId, Role? role, WebFormInput input, CancellationToken ct = default)
    {
        EnsureEditor(role);
        var form = new WebForm { CompanyId = companyId, PublicKey = NewKey() };
        await ApplyAsync(companyId, form, input, ct);
        db.WebForms.Add(form);
        await db.SaveChangesAsync(ct);
        return ToDto(form);
    }

    public async Task<WebFormDto> UpdateAsync(string companyId, Role? role, string id, WebFormInput input, CancellationToken ct = default)
    {
        EnsureEditor(role);
        var form = await FindAsync(companyId, id, ct);
        await ApplyAsync(companyId, form, input, ct);
        form.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return ToDto(form);
    }

    public async Task RemoveAsync(string companyId, Role? role, string id, CancellationToken ct = default)
    {
        EnsureEditor(role);
        db.WebForms.Remove(await FindAsync(companyId, id, ct));
        await db.SaveChangesAsync(ct);
    }

    // ---- public ----

    public async Task<PublicWebFormDto> GetPublicAsync(string key, CancellationToken ct = default)
    {
        var form = await ActiveFormAsync(key, ct);
        var company = await db.Companies.Where(c => c.Id == form.CompanyId).Select(c => c.Name).FirstAsync(ct);
        return new PublicWebFormDto(form.Title, form.Description, form.ButtonText, form.SuccessMessage,
            form.AskEmail, form.AskPhone, form.AskCompany, form.AskMessage, form.Color, company);
    }

    public async Task<WebFormSubmitResultDto> SubmitAsync(string key, WebFormSubmitRequest request, CancellationToken ct = default)
    {
        var form = await ActiveFormAsync(key, ct);

        // A bot filled the hidden field: answer like a success, store nothing.
        if (!string.IsNullOrWhiteSpace(request.Website))
        {
            return new WebFormSubmitResultDto(form.SuccessMessage);
        }

        var phone = form.AskPhone && !string.IsNullOrWhiteSpace(request.Phone) ? request.Phone.Trim() : null;
        var email = form.AskEmail && !string.IsNullOrWhiteSpace(request.Email) ? request.Email.Trim().ToLowerInvariant() : null;
        if (phone is null && email is null)
        {
            throw new CodedAppException("web_form_contact_required", "Please leave a phone number or an email.", 422);
        }

        // Everything below runs as the form's company (the request itself has no signed-in user).
        tenant.Set(form.CompanyId, Role.Owner, null);
        var companyId = form.CompanyId;
        var name = request.Name.Trim();
        var message = form.AskMessage && !string.IsNullOrWhiteSpace(request.Message) ? request.Message.Trim() : null;
        var companyName = form.AskCompany && !string.IsNullOrWhiteSpace(request.Company) ? request.Company.Trim() : null;
        var now = DateTime.UtcNow;

        var contact = await FindContactAsync(db, companyId, phone, email, ct);
        var isNew = contact is null;
        if (contact is null)
        {
            var parts = name.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            contact = new Contact
            {
                CompanyId = companyId,
                FirstName = parts.Length > 0 ? parts[0] : name,
                LastName = parts.Length > 1 ? parts[1] : null,
                Phone = phone,
                Email = email,
                CompanyName = companyName,
            };
            await ClientCompaniesService.MatchAsync(db, contact, ct);
            db.Contacts.Add(contact);
        }
        else
        {
            contact.Phone ??= phone;
            contact.Email ??= email;
            if (contact.CompanyName is null && companyName is not null)
            {
                contact.CompanyName = companyName;
                await ClientCompaniesService.MatchAsync(db, contact, ct);
            }
        }

        if (!string.IsNullOrWhiteSpace(form.Tag) && !contact.Tags.Contains(form.Tag, StringComparer.OrdinalIgnoreCase))
        {
            contact.Tags = [.. contact.Tags, form.Tag];
        }

        var ownerId = form.OwnerId ?? contact.OwnerId ?? await RotateOwnerAsync(db, companyId, ct);
        contact.OwnerId ??= ownerId;
        contact.UpdatedAt = now;

        Deal? deal = null;
        if (form.CreateDeal)
        {
            var pipeline = form.PipelineId is not null
                ? await db.Pipelines.Include(p => p.Stages).FirstOrDefaultAsync(p => p.Id == form.PipelineId && p.CompanyId == companyId, ct)
                : null;
            pipeline ??= await PipelineSupport.EnsureDefaultAsync(db, companyId, ct);
            var stage = pipeline.Stages.FirstOrDefault(s => s.Id == form.StageId)
                ?? PipelineSupport.Ordered(pipeline).FirstOrDefault(s => s.Type == PipelineStageType.Open);
            if (stage is not null)
            {
                deal = new Deal { CompanyId = companyId, ContactId = contact.Id, Title = $"{form.Name}: {name}", OwnerId = ownerId };
                PipelineSupport.MoveDeal(db, deal, pipeline, stage, null, null);
                db.Deals.Add(deal);
            }
        }

        db.Tasks.Add(new TaskItem
        {
            CompanyId = companyId,
            Title = $"{form.Name}: {name}",
            Description = Details(request, phone, email, companyName, message),
            Priority = TaskPriority.High,
            AssignedTo = ownerId,
            DueDate = now.AddHours(1),
            ContactId = contact.Id,
            DealId = deal?.Id,
        });

        await db.SaveChangesAsync(ct);

        // Counted in the database, not on the loaded row: two visitors submitting at once must not overwrite
        // each other's +1 (a lost update seen in testing).
        await db.WebForms.IgnoreQueryFilters().Where(f => f.Id == form.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(f => f.Submissions, f => f.Submissions + 1).SetProperty(f => f.LastSubmissionAt, now), ct);

        if (ownerId is not null)
        {
            await notifications.NotifyAsync(companyId, ownerId, NotificationType.WebFormSubmitted,
                $"{form.Name}: {name}", message ?? phone ?? email ?? string.Empty,
                deal is not null ? nameof(Deal) : nameof(Contact), deal?.Id ?? contact.Id, ct);
        }

        return new WebFormSubmitResultDto(form.SuccessMessage);
    }

    // ---- helpers ----

    /// <summary>The company's contact with this email, else with a phone ending in the same nine digits.</summary>
    internal static async Task<Contact?> FindContactAsync(IAppDbContext db, string companyId, string? phone, string? email, CancellationToken ct)
    {
        if (email is not null)
        {
            var byEmail = await db.Contacts.FirstOrDefaultAsync(c => c.CompanyId == companyId && !c.IsArchived && c.Email != null && c.Email.ToLower() == email, ct);
            if (byEmail is not null)
            {
                return byEmail;
            }
        }

        if (phone is null)
        {
            return null;
        }

        // Phones are typed every which way ("+992 90 000 00 01", "900000001"): compare the last nine digits.
        var digits = WhatsAppPhoneNumberNormalizer.NormalizeForMatching(phone);
        if (digits.Length < 7)
        {
            return null;
        }

        var tail = digits[^Math.Min(9, digits.Length)..];
        var candidates = await db.Contacts.Where(c => c.CompanyId == companyId && !c.IsArchived && c.Phone != null)
            .Select(c => new { c.Id, c.Phone }).ToListAsync(ct);
        var id = candidates.FirstOrDefault(c => WhatsAppPhoneNumberNormalizer.NormalizeForMatching(c.Phone).EndsWith(tail, StringComparison.Ordinal))?.Id;
        return id is null ? null : await db.Contacts.FirstAsync(c => c.Id == id, ct);
    }

    /// <summary>The next Sales user in turn (the rotation automatic leads use).</summary>
    internal static async Task<string?> RotateOwnerAsync(IAppDbContext db, string companyId, CancellationToken ct)
    {
        var settings = await db.CompanySettings.FirstOrDefaultAsync(s => s.CompanyId == companyId, ct);
        if (settings is null)
        {
            settings = new CompanySettings { CompanyId = companyId };
            db.CompanySettings.Add(settings);
        }

        return await AutoLeadDeals.NextOwnerAsync(db, companyId, settings, ct);
    }

    private static string Details(WebFormSubmitRequest r, string? phone, string? email, string? company, string? message)
    {
        var sb = new StringBuilder();
        void Line(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                sb.Append(label).Append(": ").AppendLine(value.Trim());
            }
        }

        if (message is not null)
        {
            sb.AppendLine(message).AppendLine();
        }

        Line("Phone", phone);
        Line("Email", email);
        Line("Company", company);
        Line("Page", r.PageUrl);
        Line("utm_source", r.UtmSource);
        Line("utm_medium", r.UtmMedium);
        Line("utm_campaign", r.UtmCampaign);
        return sb.ToString().Trim();
    }

    private async Task<WebForm> ActiveFormAsync(string key, CancellationToken ct) =>
        await db.WebForms.IgnoreQueryFilters().FirstOrDefaultAsync(f => f.PublicKey == key && f.IsActive, ct)
            ?? throw new NotFoundException("Form not found");

    private async Task<WebForm> FindAsync(string companyId, string id, CancellationToken ct) =>
        await db.WebForms.FirstOrDefaultAsync(f => f.Id == id && f.CompanyId == companyId, ct)
            ?? throw new NotFoundException("Form not found");

    private async Task ApplyAsync(string companyId, WebForm form, WebFormInput input, CancellationToken ct)
    {
        if (input.StageId is not null)
        {
            var stage = await db.PipelineStages.FirstOrDefaultAsync(s => s.Id == input.StageId && s.CompanyId == companyId, ct)
                ?? throw new NotFoundException("Stage not found");
            if (stage.Type != PipelineStageType.Open)
            {
                throw new CodedAppException("web_form_stage_closed", "New leads must land on an open stage.", 422);
            }

            if (input.PipelineId is not null && stage.PipelineId != input.PipelineId)
            {
                throw new CodedAppException("web_form_stage_mismatch", "The stage does not belong to the chosen pipeline.", 422);
            }

            form.PipelineId = stage.PipelineId;
        }
        else
        {
            form.PipelineId = input.PipelineId;
        }

        if (input.OwnerId is not null && !await db.Users.AnyAsync(u => u.Id == input.OwnerId && u.CompanyId == companyId, ct))
        {
            throw new NotFoundException("User not found");
        }

        form.Name = input.Name.Trim();
        form.Title = input.Title.Trim();
        form.Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();
        form.ButtonText = input.ButtonText.Trim();
        form.SuccessMessage = input.SuccessMessage.Trim();
        form.AskEmail = input.AskEmail;
        form.AskPhone = input.AskPhone;
        form.AskCompany = input.AskCompany;
        form.AskMessage = input.AskMessage;
        form.CreateDeal = input.CreateDeal;
        form.StageId = input.StageId;
        form.OwnerId = input.OwnerId;
        form.Tag = string.IsNullOrWhiteSpace(input.Tag) ? null : input.Tag.Trim();
        form.Color = input.Color;
        form.IsActive = input.IsActive;
    }

    private static void EnsureEditor(Role? role)
    {
        if (role is not { } r || !Editors.Contains(r))
        {
            throw new ForbiddenException("Only Owner/Admin/Manager can manage website forms");
        }
    }

    // 128 bits, URL-safe, no padding: unguessable, short enough for an embed snippet.
    private static string NewKey() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static WebFormDto ToDto(WebForm f) => new(
        f.Id, f.Name, f.PublicKey, f.Title, f.Description, f.ButtonText, f.SuccessMessage, f.AskEmail, f.AskPhone, f.AskCompany,
        f.AskMessage, f.CreateDeal, f.PipelineId, f.StageId, f.OwnerId, f.Tag, f.Color, f.IsActive, f.Submissions, f.LastSubmissionAt, f.CreatedAt);
}
