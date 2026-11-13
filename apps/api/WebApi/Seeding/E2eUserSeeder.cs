using System.Security.Cryptography;
using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.WebApi.Seeding;

public sealed record E2eCredentials(string OwnerEmail, string OwnerPassword, string AgentEmail, string AgentPassword);

// Creates or resets the two end-to-end test users in an EXISTING company. Development only: the
// environment check lives here (not only in the caller) so no code path can seed outside Development.
public sealed class E2eUserSeeder(IAppDbContext db, IPasswordHasher hasher, IHostEnvironment environment)
{
    public const string OwnerEmail = "e2e-owner@e2e.test";
    public const string AgentEmail = "e2e-agent@e2e.test";

    private const string PasswordAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789-_";

    public async Task<E2eCredentials> SeedAsync(string? companyId, CancellationToken ct = default)
    {
        if (!environment.IsDevelopment())
        {
            throw new InvalidOperationException("seed-e2e is only available when ASPNETCORE_ENVIRONMENT=Development");
        }

        var company = await ResolveCompanyAsync(companyId, ct);

        var ownerPassword = GeneratePassword();
        var agentPassword = GeneratePassword();
        await UpsertAsync(company.Id, OwnerEmail, "E2E Owner", Role.Owner, ownerPassword, ct);
        await UpsertAsync(company.Id, AgentEmail, "E2E Agent", Role.Sales, agentPassword, ct);
        await db.SaveChangesAsync(ct);

        return new E2eCredentials(OwnerEmail, ownerPassword, AgentEmail, agentPassword);
    }

    public static string GeneratePassword()
    {
        var chars = new char[28];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = PasswordAlphabet[RandomNumberGenerator.GetInt32(PasswordAlphabet.Length)];
        }

        return new string(chars);
    }

    private async Task<Company> ResolveCompanyAsync(string? companyId, CancellationToken ct)
    {
        var companies = db.Companies.IgnoreQueryFilters();
        if (!string.IsNullOrWhiteSpace(companyId))
        {
            return await companies.SingleOrDefaultAsync(c => c.Id == companyId, ct)
                ?? throw new InvalidOperationException("No company with that id");
        }

        var all = await companies.OrderBy(c => c.CreatedAt).Take(2).ToListAsync(ct);
        return all.Count switch
        {
            0 => throw new InvalidOperationException("There is no company to seed into"),
            1 => all[0],
            _ => throw new InvalidOperationException("More than one company exists - pass --company <companyId>"),
        };
    }

    private async Task UpsertAsync(string companyId, string email, string name, Role role, string password, CancellationToken ct)
    {
        var user = await db.Users.IgnoreQueryFilters().SingleOrDefaultAsync(u => u.Email == email, ct);
        if (user is not null && user.CompanyId != companyId)
        {
            throw new InvalidOperationException($"{email} already exists in a different company; refusing to move it");
        }

        var systemRole = SystemRoles.ForLegacyRole(role);
        var rbacRoleId = await db.Roles
            .Where(r => r.CompanyId == companyId && r.Name == systemRole)
            .Select(r => r.Id)
            .SingleOrDefaultAsync(ct);

        if (user is null)
        {
            user = new User { CompanyId = companyId, Email = email };
            db.Users.Add(user);
        }

        user.Name = name;
        user.Role = role;
        user.RbacRoleId = rbacRoleId;
        user.Status = UserStatus.Active;
        user.PasswordHash = await hasher.HashAsync(password);
        user.EmailVerificationCodeHash = null;
        user.EmailVerificationCodeExpiresAt = null;
        user.ProfileCompletedAt ??= DateTime.UtcNow; // e2e users skip the invite profile form
        user.UpdatedAt = DateTime.UtcNow;
    }
}

// `dotnet run --project WebApi -- seed-e2e [--company <id>] --out <path to .env.e2e>`
public static class E2eSeedCommand
{
    public const string Name = "seed-e2e";

    public static bool IsRequested(string[] args) => args.Contains(Name, StringComparer.OrdinalIgnoreCase);

    public static async Task<int> RunAsync(WebApplication app, string[] args)
    {
        // Rejected outside Development before any scope, DB access or file write happens.
        if (!app.Environment.IsDevelopment())
        {
            Console.Error.WriteLine($"{Name} is only available when ASPNETCORE_ENVIRONMENT=Development (current: {app.Environment.EnvironmentName}). Nothing was changed.");
            return 2;
        }

        var outPath = ArgValue(args, "--out");
        if (string.IsNullOrWhiteSpace(outPath))
        {
            Console.Error.WriteLine("--out <path to .env.e2e> is required (credentials are written there and never printed).");
            return 2;
        }

        try
        {
            await using var scope = app.Services.CreateAsyncScope();
            var seeder = ActivatorUtilities.CreateInstance<E2eUserSeeder>(scope.ServiceProvider);
            var creds = await seeder.SeedAsync(ArgValue(args, "--company"));

            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(outPath,
                $"E2E_OWNER_EMAIL={creds.OwnerEmail}\nE2E_OWNER_PASSWORD={creds.OwnerPassword}\n" +
                $"E2E_AGENT_EMAIL={creds.AgentEmail}\nE2E_AGENT_PASSWORD={creds.AgentPassword}\n");
            Console.WriteLine($"Seeded {creds.OwnerEmail} (Owner) and {creds.AgentEmail} (Sales). Credentials written to {outPath}.");
            return 0;
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static string? ArgValue(string[] args, string key)
    {
        var i = Array.FindIndex(args, a => a.Equals(key, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
