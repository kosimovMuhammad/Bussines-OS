using BusinessOS.Application.Services;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Tests.TestSupport;
using BusinessOS.WebApi.Seeding;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace BusinessOS.Tests.Unit;

// seed-demo fills a company so every screen has data, and --remove takes away exactly that and nothing else.
public class DemoDataSeederTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "BusinessOS";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class Fixture : IDisposable
    {
        public TestDb Db { get; } = new();
        public Company Company { get; }
        public User Owner { get; }
        public Contact RealContact { get; }
        public Conversation RealChat { get; }

        public Fixture()
        {
            Company = Db.Add(new Company { Name = "Acme" });
            Owner = Db.Add(new User { CompanyId = Company.Id, Name = "Olga", Email = "owner@acme.test", Role = Role.Owner });
            RealContact = Db.Add(new Contact { CompanyId = Company.Id, FirstName = "Real", Tags = ["vip"] });
            RealChat = Db.Add(new Conversation { CompanyId = Company.Id, ContactId = RealContact.Id, Channel = CommunicationChannel.Telegram, ChannelAccountId = "bot", ExternalThreadId = "42" });
            Db.Context.ChangeTracker.Clear();
        }

        public DemoDataSeeder Seeder(string env = "Development") => new(Db.Context, new FakePasswordHasher(), new Env(env));

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public async Task Seed_FillsEveryArea_WithTaggedRecords()
    {
        using var f = new Fixture();

        var result = await f.Seeder().SeedAsync(f.Company.Id);

        var ctx = f.Db.Context;
        ctx.ChangeTracker.Clear();
        Assert.Equal(3, result.Branches);
        Assert.Equal(5, result.Users);
        Assert.Equal(36, ctx.Contacts.IgnoreQueryFilters().Count(c => c.Tags.Contains(DemoDataSeeder.Tag)));
        Assert.Equal(30, ctx.Deals.IgnoreQueryFilters().Count());
        Assert.All(ctx.Deals.IgnoreQueryFilters().ToList(), d => Assert.NotNull(d.StageId)); // on the pipeline board
        Assert.True(ctx.Deals.IgnoreQueryFilters().Count(d => d.Stage == DealStage.Won) >= 5);
        Assert.Equal(28, ctx.Tasks.IgnoreQueryFilters().Count());
        Assert.True(ctx.Invoices.IgnoreQueryFilters().Count(i => i.Status == InvoiceStatus.Paid) > 0);
        Assert.True(ctx.Payments.IgnoreQueryFilters().Any());
        foreach (var channel in new[] { CommunicationChannel.Telegram, CommunicationChannel.Instagram, CommunicationChannel.Whatsapp, CommunicationChannel.Email, CommunicationChannel.Sms })
        {
            Assert.True(ctx.Conversations.IgnoreQueryFilters().Any(c => c.Channel == channel && c.ChannelAccountId == DemoDataSeeder.ChannelAccount), $"{channel} chat");
        }

        Assert.All(ctx.Conversations.IgnoreQueryFilters().Where(c => c.ChannelAccountId == DemoDataSeeder.ChannelAccount).ToList(),
            c => Assert.NotNull(c.LastMessageId));
        Assert.Equal(10, ctx.Meetings.IgnoreQueryFilters().Count());
        Assert.All(ctx.Users.IgnoreQueryFilters().Where(u => u.Email.EndsWith("@demo.test")).ToList(), u =>
        {
            Assert.NotNull(u.ProfileCompletedAt); // can sign in straight away
            Assert.NotNull(u.BranchId);
        });
        Assert.False(string.IsNullOrEmpty(result.UserPassword));
    }

    [Fact]
    public async Task Seed_Twice_IsRefused()
    {
        using var f = new Fixture();
        await f.Seeder().SeedAsync(f.Company.Id);

        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Seeder().SeedAsync(f.Company.Id));
    }

    [Fact]
    public async Task Remove_DeletesOnlyTheDemoData()
    {
        using var f = new Fixture();
        await f.Seeder().SeedAsync(f.Company.Id);

        var removed = await f.Seeder().RemoveAsync(f.Company.Id);

        var ctx = f.Db.Context;
        ctx.ChangeTracker.Clear();
        Assert.Equal(36, removed.Contacts);
        Assert.Equal(5, removed.Users);
        Assert.Equal([f.RealContact.Id], ctx.Contacts.IgnoreQueryFilters().Select(c => c.Id).ToList());
        Assert.Equal([f.RealChat.Id], ctx.Conversations.IgnoreQueryFilters().Select(c => c.Id).ToList());
        Assert.Equal([f.Owner.Id], ctx.Users.IgnoreQueryFilters().Select(u => u.Id).ToList());
        Assert.False(ctx.Deals.IgnoreQueryFilters().Any());
        Assert.False(ctx.Tasks.IgnoreQueryFilters().Any());
        Assert.False(ctx.Invoices.IgnoreQueryFilters().Any());
        Assert.False(ctx.Payments.IgnoreQueryFilters().Any());
        Assert.False(ctx.Meetings.IgnoreQueryFilters().Any());

        await f.Seeder().SeedAsync(f.Company.Id); // and it can be seeded again afterwards
    }

    [Fact]
    public async Task OutsideDevelopment_NothingHappens()
    {
        using var f = new Fixture();

        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Seeder("Production").SeedAsync(f.Company.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Seeder("Production").RemoveAsync(f.Company.Id));
        Assert.Single(f.Db.Context.Contacts.IgnoreQueryFilters());
    }
}
