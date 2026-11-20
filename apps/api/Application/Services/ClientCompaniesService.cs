using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels;
using BusinessOS.Application.ViewModels.Contacts;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

/// <summary>
/// Client organisations: their people, deals and what they owe. Money is summed in memory (SQLite in tests
/// cannot sum decimals) over the records of the companies on the current page only.
/// </summary>
public class ClientCompaniesService(IAppDbContext db)
{
    public async Task<PagedResult<ClientCompanyDto>> ListAsync(string companyId, QueryClientCompaniesRequest query, CancellationToken ct = default)
    {
        var q = db.ClientCompanies.Include(c => c.Owner).AsQueryable();
        if (!query.IncludeArchived) q = q.Where(c => !c.IsArchived);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var s = ClientCompany.Normalize(query.Search);
            q = q.Where(c => c.NormalizedName.Contains(s) || (c.TaxId != null && c.TaxId.Contains(s)) || (c.Phone != null && c.Phone.Contains(s)));
        }

        var total = await q.CountAsync(ct);
        var page = Math.Max(query.Page, 1);
        var limit = Math.Clamp(query.Limit, 1, 100);
        var items = await q.OrderBy(c => c.Name).Skip((page - 1) * limit).Take(limit).ToListAsync(ct);

        var stats = await StatsAsync(items.Select(c => c.Id).ToList(), ct);
        return new PagedResult<ClientCompanyDto>(items.Select(c => ToDto(c, stats.GetValueOrDefault(c.Id))).ToList(), page, limit, total);
    }

    public async Task<ClientCompanyDetailDto> GetAsync(string companyId, string id, CancellationToken ct = default)
    {
        var company = await db.ClientCompanies.Include(c => c.Owner).SingleOrDefaultAsync(c => c.Id == id, ct)
            ?? throw new NotFoundException("Client company not found");

        var contacts = await db.Contacts.Where(c => c.ClientCompanyId == id && !c.IsArchived).OrderBy(c => c.FirstName).ToListAsync(ct);
        var contactIds = contacts.Select(c => c.Id).ToList();
        var deals = await db.Deals.Include(d => d.PipelineStage)
            .Where(d => contactIds.Contains(d.ContactId) && !d.IsArchived)
            .OrderByDescending(d => d.UpdatedAt).ToListAsync(ct);
        var invoices = await db.Invoices.Include(i => i.Payments)
            .Where(i => contactIds.Contains(i.ContactId))
            .OrderByDescending(i => i.IssueDate).ToListAsync(ct);

        var stats = Compute(deals, invoices, contacts.Count, DateTime.UtcNow);
        return new ClientCompanyDetailDto(
            ToDto(company, stats),
            contacts.Select(c => new ClientCompanyContactDto(c.Id, c.FirstName, c.LastName, c.Position, c.Phone, c.Email)).ToList(),
            deals.Select(d => new ClientCompanyDealDto(d.Id, d.Title, d.PipelineStage?.Name ?? d.Stage.ToString(), d.PipelineStage?.Type.ToString(), d.Value, d.Currency, d.ContactId)).ToList(),
            invoices.Select(i => new ClientCompanyInvoiceDto(i.Id, i.InvoiceNumber, i.Status.ToString(), i.Amount, i.Payments.Sum(p => p.Amount), i.Currency, i.DueDate, i.ContactId)).ToList());
    }

    public async Task<ClientCompanyDto> CreateAsync(string companyId, CreateClientCompanyRequest request, CancellationToken ct = default)
    {
        var name = request.Name.Trim();
        await EnsureUniqueAsync(name, null, ct);
        await ValidateOwnerAsync(companyId, request.OwnerId, ct);

        var company = new ClientCompany
        {
            CompanyId = companyId,
            Name = name,
            NormalizedName = ClientCompany.Normalize(name),
            TaxId = Clean(request.TaxId),
            Phone = Clean(request.Phone),
            Email = Clean(request.Email),
            Address = Clean(request.Address),
            Industry = Clean(request.Industry),
            Notes = Clean(request.Notes),
            OwnerId = request.OwnerId,
        };
        db.ClientCompanies.Add(company);

        // people already typed with this company name join it right away
        var matching = await db.Contacts.Where(c => c.ClientCompanyId == null && c.CompanyName != null).ToListAsync(ct);
        foreach (var c in matching.Where(c => ClientCompany.Normalize(c.CompanyName!) == company.NormalizedName))
        {
            c.ClientCompanyId = company.Id;
            c.CompanyName = company.Name;
        }

        await db.SaveChangesAsync(ct);
        return (await GetAsync(companyId, company.Id, ct)).Company;
    }

    public async Task<ClientCompanyDto> UpdateAsync(string companyId, string id, UpdateClientCompanyRequest request, CancellationToken ct = default)
    {
        var company = await db.ClientCompanies.SingleOrDefaultAsync(c => c.Id == id, ct)
            ?? throw new NotFoundException("Client company not found");

        if (request.Name is not null && request.Name.Trim() != company.Name)
        {
            var name = request.Name.Trim();
            await EnsureUniqueAsync(name, company.Id, ct);
            company.Name = name;
            company.NormalizedName = ClientCompany.Normalize(name);
            // the contacts' free-text company name follows the rename
            var people = await db.Contacts.Where(c => c.ClientCompanyId == company.Id).ToListAsync(ct);
            foreach (var c in people) c.CompanyName = name;
        }
        if (request.TaxId is not null) company.TaxId = Clean(request.TaxId);
        if (request.Phone is not null) company.Phone = Clean(request.Phone);
        if (request.Email is not null) company.Email = Clean(request.Email);
        if (request.Address is not null) company.Address = Clean(request.Address);
        if (request.Industry is not null) company.Industry = Clean(request.Industry);
        if (request.Notes is not null) company.Notes = Clean(request.Notes);
        if (request.OwnerId is not null)
        {
            await ValidateOwnerAsync(companyId, request.OwnerId == "" ? null : request.OwnerId, ct);
            company.OwnerId = request.OwnerId == "" ? null : request.OwnerId;
        }
        company.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        return (await GetAsync(companyId, company.Id, ct)).Company;
    }

    /// <summary>Deletes the company; its people stay (unlinked) and keep the company name as text.</summary>
    public async Task RemoveAsync(string companyId, string id, CancellationToken ct = default)
    {
        var company = await db.ClientCompanies.SingleOrDefaultAsync(c => c.Id == id, ct)
            ?? throw new NotFoundException("Client company not found");
        var people = await db.Contacts.Where(c => c.ClientCompanyId == id).ToListAsync(ct);
        foreach (var c in people) c.ClientCompanyId = null;
        db.ClientCompanies.Remove(company);
        await db.SaveChangesAsync(ct);
    }

    public async Task LinkContactAsync(string companyId, string id, string contactId, CancellationToken ct = default)
    {
        var company = await db.ClientCompanies.SingleOrDefaultAsync(c => c.Id == id, ct)
            ?? throw new NotFoundException("Client company not found");
        var contact = await db.Contacts.SingleOrDefaultAsync(c => c.Id == contactId, ct)
            ?? throw new NotFoundException("Contact not found");
        contact.ClientCompanyId = company.Id;
        contact.CompanyName = company.Name;
        contact.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task UnlinkContactAsync(string companyId, string id, string contactId, CancellationToken ct = default)
    {
        var contact = await db.Contacts.SingleOrDefaultAsync(c => c.Id == contactId && c.ClientCompanyId == id, ct)
            ?? throw new NotFoundException("Contact is not in this company");
        contact.ClientCompanyId = null;
        contact.CompanyName = null;
        contact.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// One-off tidy-up for data typed before client companies existed: every distinct company name on contacts
    /// becomes a client company (or joins the existing one with that name) and the contacts are linked to it.
    /// </summary>
    public async Task<ImportClientCompaniesResult> ImportFromContactsAsync(string companyId, CancellationToken ct = default)
    {
        var loose = await db.Contacts.Where(c => c.ClientCompanyId == null && c.CompanyName != null && c.CompanyName != "").ToListAsync(ct);
        var existing = await db.ClientCompanies.ToDictionaryAsync(c => c.NormalizedName, ct);
        int created = 0, linked = 0;

        foreach (var group in loose.GroupBy(c => ClientCompany.Normalize(c.CompanyName!)).Where(g => g.Key.Length > 0))
        {
            if (!existing.TryGetValue(group.Key, out var company))
            {
                // the most common spelling among the contacts becomes the company name
                var name = group.GroupBy(c => c.CompanyName!.Trim()).OrderByDescending(g => g.Count()).First().Key;
                company = new ClientCompany { CompanyId = companyId, Name = name, NormalizedName = group.Key };
                db.ClientCompanies.Add(company);
                existing[group.Key] = company;
                created++;
            }
            foreach (var c in group)
            {
                c.ClientCompanyId = company.Id;
                c.CompanyName = company.Name;
                linked++;
            }
        }

        await db.SaveChangesAsync(ct);
        return new ImportClientCompaniesResult(created, linked);
    }

    /// <summary>Links a contact to the client company whose name equals its free-text company name (or unlinks it).</summary>
    public static async Task MatchAsync(IAppDbContext db, Contact contact, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(contact.CompanyName))
        {
            contact.ClientCompanyId = null;
            return;
        }
        var key = ClientCompany.Normalize(contact.CompanyName);
        contact.ClientCompanyId = await db.ClientCompanies.Where(c => c.NormalizedName == key).Select(c => c.Id).FirstOrDefaultAsync(ct);
    }

    private sealed record Stats(int Contacts, int OpenDeals, decimal OpenValue, decimal WonValue, decimal Debt, decimal Overdue);

    private async Task<Dictionary<string, Stats>> StatsAsync(List<string> companyIds, CancellationToken ct)
    {
        if (companyIds.Count == 0) return [];
        var contacts = await db.Contacts.Where(c => c.ClientCompanyId != null && companyIds.Contains(c.ClientCompanyId) && !c.IsArchived)
            .Select(c => new { c.Id, c.ClientCompanyId }).ToListAsync(ct);
        var contactIds = contacts.Select(c => c.Id).ToList();
        var deals = await db.Deals.Include(d => d.PipelineStage).Where(d => contactIds.Contains(d.ContactId) && !d.IsArchived).ToListAsync(ct);
        var invoices = await db.Invoices.Include(i => i.Payments).Where(i => contactIds.Contains(i.ContactId)).ToListAsync(ct);
        var now = DateTime.UtcNow;

        return contacts.GroupBy(c => c.ClientCompanyId!).ToDictionary(g => g.Key, g =>
        {
            var ids = g.Select(c => c.Id).ToHashSet();
            return Compute(deals.Where(d => ids.Contains(d.ContactId)).ToList(), invoices.Where(i => ids.Contains(i.ContactId)).ToList(), ids.Count, now);
        });
    }

    private static Stats Compute(List<Deal> deals, List<Invoice> invoices, int contactCount, DateTime now)
    {
        var open = deals.Where(DealNextSteps.IsOpenDeal).ToList();
        var won = deals.Where(d => d.PipelineStage?.Type == PipelineStageType.Won || (d.PipelineStage is null && d.Stage == DealStage.Won));
        decimal debt = 0, overdue = 0;
        foreach (var i in invoices.Where(i => i.Status is not (InvoiceStatus.Paid or InvoiceStatus.Cancelled)))
        {
            var left = Math.Max(0, i.Amount - i.Payments.Sum(p => p.Amount));
            debt += left;
            if (i.DueDate < now) overdue += left;
        }
        return new Stats(contactCount, open.Count, open.Sum(d => d.Value), won.Sum(d => d.Value), debt, overdue);
    }

    private static ClientCompanyDto ToDto(ClientCompany c, Stats? s) => new(
        c.Id, c.Name, c.TaxId, c.Phone, c.Email, c.Address, c.Industry, c.Notes, c.OwnerId, c.Owner?.Name,
        s?.Contacts ?? 0, s?.OpenDeals ?? 0, s?.OpenValue ?? 0, s?.WonValue ?? 0, s?.Debt ?? 0, s?.Overdue ?? 0,
        c.IsArchived, c.CreatedAt, c.UpdatedAt);

    private async Task EnsureUniqueAsync(string name, string? exceptId, CancellationToken ct)
    {
        var key = ClientCompany.Normalize(name);
        if (await db.ClientCompanies.AnyAsync(c => c.NormalizedName == key && c.Id != exceptId, ct))
            throw new CodedAppException("company_exists", $"A client company named \"{name}\" already exists", 409);
    }

    private async Task ValidateOwnerAsync(string companyId, string? ownerId, CancellationToken ct)
    {
        if (ownerId is null) return;
        if (!await db.Users.AnyAsync(u => u.Id == ownerId && u.CompanyId == companyId, ct))
            throw new NotFoundException("Owner not found");
    }

    private static string? Clean(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
}
