using BusinessOS.Application.Services;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using BusinessOS.WebApi.Seeding;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;

namespace BusinessOS.Tests.Unit;

public class E2eSeedTests
{
    private static IHostEnvironment Env(string name) => new HostingEnvironment { EnvironmentName = name };

    private static async Task<Company> SeedCompanyAsync(TestDb db)
    {
        var company = new Company { Name = "Acme" };
        db.Context.Companies.Add(company);
        await db.Context.SaveChangesAsync();
        await new RoleSeedingService(db.Context).SeedDefaultRolesAsync(company.Id);
        return company;
    }

    [Fact]
    public async Task Seed_creates_active_verified_owner_and_sales_users_with_working_passwords()
    {
        using var db = new TestDb();
        var company = await SeedCompanyAsync(db);
        var hasher = new FakePasswordHasher();

        var creds = await new E2eUserSeeder(db.Context, hasher, Env(Environments.Development)).SeedAsync(null);

        var owner = await db.Context.Users.IgnoreQueryFilters().SingleAsync(u => u.Email == creds.OwnerEmail);
        var agent = await db.Context.Users.IgnoreQueryFilters().SingleAsync(u => u.Email == creds.AgentEmail);
        Assert.Equal(company.Id, owner.CompanyId);
        Assert.Equal(Role.Owner, owner.Role);
        Assert.Equal(Role.Sales, agent.Role);
        Assert.All(new[] { owner, agent }, u =>
        {
            Assert.Equal(UserStatus.Active, u.Status);
            Assert.Null(u.EmailVerificationCodeHash);
            Assert.NotNull(u.RbacRoleId);
        });
        Assert.True(await hasher.VerifyAsync(owner.PasswordHash!, creds.OwnerPassword));
        Assert.True(await hasher.VerifyAsync(agent.PasswordHash!, creds.AgentPassword));
        Assert.True(creds.OwnerPassword.Length >= 24);
        Assert.NotEqual(creds.OwnerPassword, creds.AgentPassword);
    }

    [Fact]
    public async Task Seed_is_a_reset_when_run_again_new_passwords_no_duplicate_users()
    {
        using var db = new TestDb();
        await SeedCompanyAsync(db);
        var seeder = new E2eUserSeeder(db.Context, new FakePasswordHasher(), Env(Environments.Development));

        var first = await seeder.SeedAsync(null);
        var owner = await db.Context.Users.IgnoreQueryFilters().SingleAsync(u => u.Email == first.OwnerEmail);
        owner.Status = UserStatus.Suspended;
        owner.Role = Role.Employee;
        await db.Context.SaveChangesAsync();

        var second = await seeder.SeedAsync(null);

        Assert.NotEqual(first.OwnerPassword, second.OwnerPassword);
        Assert.Equal(2, await db.Context.Users.IgnoreQueryFilters().CountAsync());
        var reset = await db.Context.Users.IgnoreQueryFilters().SingleAsync(u => u.Email == first.OwnerEmail);
        Assert.Equal(UserStatus.Active, reset.Status);
        Assert.Equal(Role.Owner, reset.Role);
    }

    [Fact]
    public async Task Seed_with_several_companies_requires_an_explicit_company()
    {
        using var db = new TestDb();
        await SeedCompanyAsync(db);
        var second = await SeedCompanyAsync(db);
        var seeder = new E2eUserSeeder(db.Context, new FakePasswordHasher(), Env(Environments.Development));

        await Assert.ThrowsAsync<InvalidOperationException>(() => seeder.SeedAsync(null));
        await seeder.SeedAsync(second.Id);

        Assert.Equal(2, await db.Context.Users.IgnoreQueryFilters().CountAsync(u => u.CompanyId == second.Id));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData("")]
    public async Task Seeder_refuses_to_run_outside_Development_and_writes_nothing(string environment)
    {
        using var db = new TestDb();
        await SeedCompanyAsync(db);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new E2eUserSeeder(db.Context, new FakePasswordHasher(), Env(environment)).SeedAsync(null));

        Assert.Equal(0, await db.Context.Users.IgnoreQueryFilters().CountAsync());
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task Command_is_rejected_outside_Development_before_touching_the_database_or_the_file(string environment)
    {
        var outFile = Path.Combine(Path.GetTempPath(), $"e2e-{Guid.NewGuid():N}.env");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        await using var app = builder.Build();

        var exit = await E2eSeedCommand.RunAsync(app, ["seed-e2e", "--out", outFile]);

        Assert.NotEqual(0, exit);
        Assert.False(File.Exists(outFile));
    }

    [Fact]
    public void Command_is_only_recognised_by_its_exact_argument()
    {
        Assert.True(E2eSeedCommand.IsRequested(["seed-e2e"]));
        Assert.False(E2eSeedCommand.IsRequested([]));
        Assert.False(E2eSeedCommand.IsRequested(["--urls", "http://x"]));
    }
}
