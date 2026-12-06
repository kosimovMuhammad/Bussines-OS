using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Company;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

public class CompanyService(IAppDbContext db, IAuditLogService auditLog, IPasswordHasher passwordHasher, ICompanyDataPurger dataPurger) : ICompanyService
{
    public async Task<CompanyDto> GetAsync(string companyId, CancellationToken cancellationToken = default) =>
        ToDto(await FindAsync(companyId, cancellationToken));

    public async Task<CompanyDto> UpdateAsync(string companyId, string actorUserId, UpdateCompanyRequest request, CancellationToken cancellationToken = default)
    {
        var company = await FindAsync(companyId, cancellationToken);

        if (request.Name is not null) company.Name = request.Name;
        if (request.Industry is not null) company.Industry = request.Industry;
        if (request.Timezone is not null) company.Timezone = request.Timezone;

        auditLog.Log(companyId, actorUserId, "settings.updated", "Company", companyId, new { request.Name, request.Industry, request.Timezone });
        await db.SaveChangesAsync(cancellationToken);
        return ToDto(company);
    }

    public async Task<CompanyDto> UpdatePlanAsync(string companyId, string actorUserId, UpdatePlanRequest request, CancellationToken cancellationToken = default)
    {
        var company = await FindAsync(companyId, cancellationToken);
        var previousPlan = company.Plan;
        company.Plan = request.Plan;

        auditLog.Log(companyId, actorUserId, "billing.plan_changed", "Company", companyId, new { from = previousPlan.ToString(), to = request.Plan.ToString() });
        await db.SaveChangesAsync(cancellationToken);
        return ToDto(company);
    }

    public async Task TransferOwnershipAsync(string companyId, string actorUserId, TransferOwnershipRequest request, CancellationToken cancellationToken = default)
    {
        var actor = await db.Users.SingleOrDefaultAsync(u => u.Id == actorUserId && u.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("User not found");

        if (actor.Role != Role.Owner)
        {
            throw new ForbiddenException("Only the current owner can transfer ownership");
        }

        if (actor.PasswordHash is null || !await passwordHasher.VerifyAsync(actor.PasswordHash, request.CurrentPassword))
        {
            throw new UnauthorizedAppException("Current password is incorrect");
        }

        if (request.NewOwnerUserId == actor.Id)
        {
            throw new ConflictException("This user is already the owner");
        }

        var newOwner = await db.Users.SingleOrDefaultAsync(u => u.Id == request.NewOwnerUserId && u.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("New owner not found in this company");

        if (newOwner.Status != UserStatus.Active)
        {
            throw new ConflictException("The new owner must be an active user");
        }

        actor.Role = Role.Admin;
        newOwner.Role = Role.Owner;

        // Single SaveChangesAsync call makes this atomic - the audit entry and both role
        // changes commit together or not at all, no explicit transaction needed.
        auditLog.Log(companyId, actor.Id, "security.ownership_transferred", "Company", companyId,
            new { previousOwnerId = actor.Id, newOwnerId = newOwner.Id, severity = "high" });

        await db.SaveChangesAsync(cancellationToken);
    }

    // Permanent: every user, contact, deal, file record etc. of the company goes with it. Only the owner,
    // with their password and the exact company name, can do it.
    public async Task DeleteAsync(string companyId, string actorUserId, DeleteCompanyRequest request, CancellationToken cancellationToken = default)
    {
        var actor = await db.Users.SingleOrDefaultAsync(u => u.Id == actorUserId && u.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("User not found");

        if (actor.Role != Role.Owner)
        {
            throw new ForbiddenException("Only the owner can delete the company");
        }

        // 400, not 401: a wrong password here is a form error, not an expired session.
        if (actor.PasswordHash is null || !await passwordHasher.VerifyAsync(actor.PasswordHash, request.CurrentPassword))
        {
            throw new BadRequestException("Current password is incorrect");
        }

        var company = await FindAsync(companyId, cancellationToken);
        if (!string.Equals(company.Name.Trim(), request.CompanyName.Trim(), StringComparison.Ordinal))
        {
            throw new BadRequestException("Company name does not match");
        }

        await dataPurger.PurgeAsync(companyId, cancellationToken);
    }

    public async Task<IntegrationsStatusDto> GetIntegrationsAsync(string companyId, CancellationToken cancellationToken = default)
    {
        var whatsappConnected = await db.WhatsAppAccounts.AnyAsync(w => w.CompanyId == companyId, cancellationToken);
        var mailboxes = await db.OAuthConnections
            .Where(o => o.CompanyId == companyId && (o.Provider == OAuthProvider.Google || o.Provider == OAuthProvider.Microsoft))
            .Select(o => new { o.Provider, Dead = o.EmailSyncError == EmailAccessTokens.ReconnectRequired })
            .ToListAsync(cancellationToken);

        // Connected = stored; NeedsReconnect = every stored mailbox of that provider was refused by the provider.
        IntegrationStatus Mailbox(OAuthProvider provider)
        {
            var rows = mailboxes.Where(m => m.Provider == provider).ToList();
            return new IntegrationStatus(rows.Count > 0, ComingSoon: false, NeedsReconnect: rows.Count > 0 && rows.All(r => r.Dead));
        }

        return new IntegrationsStatusDto(
            Whatsapp: new IntegrationStatus(whatsappConnected, ComingSoon: false),
            Gmail: Mailbox(OAuthProvider.Google),
            Outlook: Mailbox(OAuthProvider.Microsoft),
            Telegram: new IntegrationStatus(false, ComingSoon: true),
            Stripe: new IntegrationStatus(false, ComingSoon: true),
            Paypal: new IntegrationStatus(false, ComingSoon: true));
    }

    private async Task<Domain.Entities.Company> FindAsync(string companyId, CancellationToken cancellationToken) =>
        await db.Companies.SingleOrDefaultAsync(c => c.Id == companyId, cancellationToken)
        ?? throw new NotFoundException("Company not found");

    private static CompanyDto ToDto(Domain.Entities.Company company) => new(
        company.Id, company.Name, company.Industry, company.Plan.ToString(), company.Timezone, company.CreatedAt);
}
