using BusinessOS.Application.Abstraction;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

// Optional automation (CompanySettings.AutoCreateLeadDeals, off by default): when an inbound message
// from an unknown sender makes the system create a Contact, also open a Lead deal for it and assign it
// round-robin to the company's active Sales users.
//
// Called right after `db.Contacts.Add(contact)` in the inbound paths. It only ADDS to the context; the
// caller's existing SaveChanges persists contact, message and deal together (all or nothing), so a
// webhook retry cannot leave a contact without its deal or the reverse.
//
// Deliberately not routed through DealsService: webhooks have no current user or tenant, and
// the plan's max-deals limit is not enforced for these automatic leads.
internal static class AutoLeadDeals
{
    public static async Task AddForNewContactAsync(IAppDbContext db, string companyId, Contact contact, CancellationToken ct)
    {
        var settings = await db.CompanySettings.SingleOrDefaultAsync(s => s.CompanyId == companyId, ct);
        if (settings is not { AutoCreateLeadDeals: true })
        {
            return;
        }

        var pipeline = await PipelineSupport.EnsureDefaultAsync(db, companyId, ct);
        var stage = PipelineSupport.FindByLegacy(pipeline, DealStage.Lead);
        if (stage is null)
        {
            return; // a default pipeline without any open stage: nothing sensible to do
        }

        var ownerId = await NextOwnerAsync(db, companyId, settings, ct);

        var name = string.Join(' ', new[] { contact.FirstName, contact.LastName }.Where(p => !string.IsNullOrWhiteSpace(p)));
        var deal = new Deal
        {
            CompanyId = companyId,
            ContactId = contact.Id,
            Title = string.IsNullOrWhiteSpace(name) ? "New lead" : $"New lead: {name}",
            OwnerId = ownerId,
        };
        PipelineSupport.MoveDeal(db, deal, pipeline, stage, userId: null, lostReason: null);
        db.Deals.Add(deal);
    }

    // Next Sales user after the one who got the previous automatic lead (ordered by creation, wrapping
    // around), so new and removed users slot in without resetting the rotation. No Sales user: unassigned.
    internal static async Task<string?> NextOwnerAsync(IAppDbContext db, string companyId, CompanySettings settings, CancellationToken ct)
    {
        var salesIds = await db.Users
            .Where(u => u.CompanyId == companyId && u.Role == Role.Sales && u.Status == UserStatus.Active)
            .OrderBy(u => u.CreatedAt).ThenBy(u => u.Id)
            .Select(u => u.Id)
            .ToListAsync(ct);
        if (salesIds.Count == 0)
        {
            return null;
        }

        var last = settings.AutoLeadLastOwnerId is null ? -1 : salesIds.IndexOf(settings.AutoLeadLastOwnerId);
        var next = salesIds[(last + 1) % salesIds.Count];
        settings.AutoLeadLastOwnerId = next;
        return next;
    }
}
