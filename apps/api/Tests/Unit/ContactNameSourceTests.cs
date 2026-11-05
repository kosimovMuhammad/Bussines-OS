using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using BusinessOS.Infrastructure.Migrations;
using BusinessOS.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Tests.Unit;

public class ContactNameSourceTests
{
    [Fact]
    public void Backfill_MarksOnlySystemCreatedChatContactsAsAuto_AndIsIdempotent()
    {
        using var db = new TestDb();
        var company = db.Add(new Company { Name = "Acme" });
        var typed = db.Add(new Contact { CompanyId = company.Id, FirstName = "Typed by a person" });
        var tgAuto = db.Add(new Contact { CompanyId = company.Id, FirstName = "Telegram 5" });
        var tgLinkedByHand = db.Add(new Contact { CompanyId = company.Id, FirstName = "Hand linked" });
        var igAuto = db.Add(new Contact { CompanyId = company.Id, FirstName = "Instagram 9" });
        db.Add(new TelegramChatLink { CompanyId = company.Id, TelegramAccountId = "b", ChatId = 5, ContactId = tgAuto.Id, LinkMethod = TelegramLinkMethod.AutoCreated });
        db.Add(new TelegramChatLink { CompanyId = company.Id, TelegramAccountId = "b", ChatId = 6, ContactId = tgLinkedByHand.Id, LinkMethod = TelegramLinkMethod.ManuallyLinked });
        db.Add(new InstagramConversationLink { CompanyId = company.Id, InstagramScopedId = "9", ContactId = igAuto.Id, LinkMethod = InstagramLinkMethod.AutoCreated });

        for (var run = 0; run < 2; run++)
        {
            foreach (var statement in ContactNameSourceBackfillSql.Statements)
            {
                db.Context.Database.ExecuteSqlRaw(statement);
            }
        }

        db.Context.ChangeTracker.Clear();
        NameSource Of(Contact c) => db.Context.Contacts.Single(x => x.Id == c.Id).NameSource;
        Assert.Equal(NameSource.Manual, Of(typed));
        Assert.Equal(NameSource.Auto, Of(tgAuto));
        Assert.Equal(NameSource.Manual, Of(tgLinkedByHand));
        Assert.Equal(NameSource.Auto, Of(igAuto));
    }
}
