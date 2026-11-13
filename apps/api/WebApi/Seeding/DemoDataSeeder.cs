using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Application.Services;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.WebApi.Seeding;

public sealed record DemoSeedResult(
    int Branches, int Users, int Contacts, int Deals, int Tasks, int Invoices, int Payments, int Conversations, int Messages, int Meetings,
    IReadOnlyList<string> UserEmails, string UserPassword);

public sealed record DemoRemoveResult(int Users, int Contacts, int Deals, int Tasks, int Invoices, int Conversations, int Messages, int Meetings);

// Fills an EXISTING company with realistic demo data (Tajik names, Dushanbe / Khujand / Bokhtar, TJS) so every screen -
// inbox, pipeline, tasks, invoices, calendar, reports, the AI assistant - has something to show. Development only.
//
// Everything it creates is findable again: contacts carry the "demo" tag, staff use @demo.test addresses, invoices are
// numbered DEMO-xxxx, chats run on the "demo" channel account. RemoveAsync deletes exactly that and nothing else.
// The demo chats are not connected to a real Telegram/Instagram/WhatsApp account, so replying to them fails on send.
public sealed class DemoDataSeeder(IAppDbContext db, IPasswordHasher hasher, IHostEnvironment environment)
{
    public const string Tag = "demo";
    public const string EmailDomain = "demo.test";
    public const string ChannelAccount = "demo";
    public const string InvoicePrefix = "DEMO-";

    // Fixed seed: every run produces the same names and amounts, so screenshots and AI answers are reproducible.
    private readonly Random random = new(20261113);

    private static readonly string[] FirstNames =
    [
        "Фирӯз", "Шаҳноза", "Бахтиёр", "Мадина", "Рустам", "Нигора", "Далер", "Зарина", "Ҷамшед", "Малика",
        "Комрон", "Гулнора", "Суҳроб", "Дилноза", "Парвиз", "Сабрина", "Алишер", "Нилуфар", "Фаррух", "Манижа",
        "Илҳом", "Шабнам", "Аброр", "Тахмина", "Муҳаммад", "Зулфия", "Сино", "Фарзона", "Хусрав", "Ситора",
        "Умед", "Меҳрона", "Акбар", "Лайло", "Беҳрӯз", "Насиба",
    ];

    private static readonly string[] LastNames =
    [
        "Раҳимов", "Каримова", "Назаров", "Юсуфова", "Саидов", "Ҳасанова", "Шарипов", "Мирзоева", "Холов", "Қодирова",
        "Азизов", "Исмоилова", "Сафаров", "Давлатова", "Ғафуров", "Наимова", "Олимов", "Тошева", "Ҷӯраев", "Бобоева",
    ];

    private static readonly string[] Companies =
    [
        "ҶДММ «Сомон Трейд»", "ҶСП «Помир Бетон»", "ҶДММ «Хуҷанд Агро»", "ҶДММ «Бохтар Логистика»", "ҶДММ «Душанбе Мебел»",
        "ҶДММ «Зарафшон Сохтмон»", "ҶДММ «Вахш Энерҷи»", "Клиникаи «Шифо»", "Маркази таълимии «Дониш»", "ҶДММ «Ориён Фуд»",
        "ҶДММ «Кӯҳистон Тур»", "Мағозаи «Бозори Нав»",
    ];

    private static readonly string[] Positions = ["Директор", "Менеҷери харид", "Сармуҳосиб", "Соҳибкор", "Роҳбари филиал", "Менеҷери логистика"];

    private static readonly string[] DealTitles =
    [
        "Таҳвили семент 40 тонна", "Мебели офисӣ барои филиал", "Хизматрасонии логистикӣ (6 моҳ)", "Таҷҳизоти тиббӣ", "Курси омӯзиши кормандон",
        "Арматура A500 — 12 тонна", "Таъмири анбор", "Насби камераҳои видеоназорат", "Шартномаи солонаи хизматрасонӣ", "Таҳвили маҳсулоти хӯрокворӣ",
        "Тури корпоративӣ ба Искандаркӯл", "Компютерҳо барои мактаб", "Генератори барқ 50 кВт", "Рекламаи беруна (3 моҳ)", "Халтаҳои бастубандӣ",
    ];

    private static readonly string[] LostReasons = ["Нарх баланд буд", "Рақиб арзонтар пешниҳод кард", "Мизоҷ ҷавоб намедиҳад", "Буҷет бекор шуд"];

    private static readonly string[] TaskTitles =
    [
        "Ба мизоҷ занг задан", "Пешниҳоди нархро фиристодан", "Шартномаро тайёр кардан", "Вохӯрӣ дар офиси мизоҷ", "Ҳисобномаро фиристодан",
        "Пардохтро тафтиш кардан", "Намунаҳоро расонидан", "Шарҳи мизоҷро сабт кардан", "Ҳуҷҷатҳоро ба муҳосибот додан", "Тахфифро бо роҳбар мувофиқа кардан",
    ];

    // A short customer thread per chat: (inbound?, text). Mixed Russian / Tajik, as real chats in the region are.
    private static readonly (bool In, string Text)[][] Threads =
    [
        [(true, "Ассалому алайкум! Нархи семент барои 40 тонна чанд мешавад?"), (false, "Ваалейкум ассалом! 40 тонна — 1 450 TJS барои ҳар тонна, бо расонидан ба Душанбе."), (true, "Агар 60 тонна гирем, тахфиф ҳаст?"), (false, "Ҳа, аз 50 тонна боло 3% тахфиф. Пешниҳодро фиристам?"), (true, "Ҳа, фиристед лутфан.")],
        [(true, "Здравствуйте! Доставка в Худжанд возможна на этой неделе?"), (false, "Здравствуйте! Да, отправим в четверг, будет в пятницу."), (true, "Отлично. Оплата картой или переводом?"), (false, "Можно и так, и так. Счёт пришлём сегодня.")],
        [(true, "Салом. Ҳисобномаро гирифтам, ташаккур."), (false, "Хоҳиш мекунам! Пардохт то 20-ум лозим аст."), (true, "Хуб, имрӯз пардохт мекунем.")],
        [(true, "Добрый день, у вас есть офисные кресла в наличии?"), (false, "Добрый день! Есть 24 штуки, модель Comfort — 890 TJS."), (true, "Нам нужно 15. Можно посмотреть вживую?"), (false, "Конечно, шоурум на Рудаки 45, с 9 до 18."), (true, "Завтра приедем в 11:00.")],
        [(true, "Ассалому алайкум, курси Excel кай сар мешавад?"), (false, "Ваалейкум ассалом! Гурӯҳи нав аз 1-уми декабр, 12 дарс."), (true, "Барои 8 корманд нарх чанд аст?"), (false, "Барои гурӯҳ — 3 200 TJS. Шартномаро тайёр кунем?")],
        [(true, "Здравствуйте, камера на складе снова не работает."), (false, "Здравствуйте! Мастер приедет сегодня до 17:00."), (true, "Спасибо, ждём.")],
        [(true, "Салом, генератор 50 кВт ҳаст?"), (false, "Салом! Ҳа, ду дона дар анбори Бохтар."), (true, "Расонидан ба Ваҳдат мумкин аст?"), (false, "Мумкин, 450 TJS. Имрӯз фармоиш диҳед, пагоҳ мерасонем."), (true, "Хуб, фармоиш медиҳем.")],
        [(true, "Можно счёт на юрлицо?"), (false, "Да, пришлите реквизиты, выставим в течение часа."), (true, "Отправил реквизиты на почту.")],
    ];

    public async Task<DemoSeedResult> SeedAsync(string? companyId, CancellationToken ct = default)
    {
        EnsureDevelopment();
        var company = await ResolveCompanyAsync(companyId, ct);
        if (await db.Contacts.IgnoreQueryFilters().AnyAsync(c => c.CompanyId == company.Id && c.Tags.Contains(Tag), ct))
        {
            throw new InvalidOperationException("This company already has demo data. Run seed-demo --remove first.");
        }

        var now = DateTime.UtcNow;
        var branches = await EnsureBranchesAsync(company.Id, ct);

        // Staff: the company's owner plus five demo colleagues in different branches and roles.
        var owner = await db.Users.IgnoreQueryFilters().Where(u => u.CompanyId == company.Id && u.Role == Role.Owner)
            .OrderBy(u => u.CreatedAt).FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("The company has no owner to attach the demo data to.");
        var password = E2eUserSeeder.GeneratePassword();
        var passwordHash = await hasher.HashAsync(password);
        var roles = await db.Roles.IgnoreQueryFilters().Where(r => r.CompanyId == company.Id).ToListAsync(ct);
        var staffSpecs = new (string Name, string Email, Role Role, Branch Branch)[]
        {
            ("Комрон Назаров", "manager", Role.Manager, branches[0]),
            ("Шаҳноза Каримова", "sales.dushanbe", Role.Sales, branches[0]),
            ("Фаррух Юсупов", "sales.khujand", Role.Sales, branches[1]),
            ("Зарина Ҳасанова", "support", Role.Support, branches[2]),
            ("Илҳом Саидов", "employee", Role.Employee, branches[0]),
        };
        var staff = new List<User>();
        foreach (var (name, local, role, branch) in staffSpecs)
        {
            var email = $"{local}@{EmailDomain}";
            if (await db.Users.IgnoreQueryFilters().AnyAsync(u => u.Email == email, ct))
            {
                throw new InvalidOperationException($"{email} already exists. Run seed-demo --remove first.");
            }

            var user = new User
            {
                CompanyId = company.Id, Name = name, Email = email, Role = role, PasswordHash = passwordHash, Status = UserStatus.Active,
                RbacRoleId = roles.FirstOrDefault(r => r.Name == SystemRoles.ForLegacyRole(role))?.Id, BranchId = branch.Id,
                Phone = Phone(), ProfileCompletedAt = now, CreatedAt = now.AddDays(-150),
            };
            db.Users.Add(user);
            staff.Add(user);
        }

        var sellers = new List<User> { owner, staff[0], staff[1], staff[2] };

        // Contacts.
        var contacts = new List<Contact>();
        for (var i = 0; i < FirstNames.Length; i++)
        {
            var created = now.AddDays(-random.Next(5, 180));
            var contact = new Contact
            {
                CompanyId = company.Id, FirstName = FirstNames[i], LastName = LastNames[i % LastNames.Length],
                Phone = Phone(), Email = $"client{i + 1:00}@{EmailDomain}", CompanyName = Companies[i % Companies.Length],
                Position = Positions[i % Positions.Length], BranchId = branches[i % branches.Count].Id, OwnerId = sellers[i % sellers.Count].Id,
                Tags = [Tag, i % 3 == 0 ? "VIP" : i % 3 == 1 ? "яклухт" : "чакана"], CreatedAt = created, UpdatedAt = created,
                Notes = i % 4 == 0 ? "Мизоҷи доимӣ, пардохтҳо сари вақт." : null,
            };
            db.Contacts.Add(contact);
            contacts.Add(contact);
        }

        // Deals across the default pipeline; won deals spread over the last six months so revenue reports have a curve.
        var pipeline = await PipelineSupport.EnsureDefaultAsync(db, company.Id, ct);
        var stagePlan = new[]
        {
            DealStage.Lead, DealStage.Lead, DealStage.Lead, DealStage.Lead, DealStage.Lead,
            DealStage.Qualified, DealStage.Qualified, DealStage.Qualified, DealStage.Qualified,
            DealStage.Proposal, DealStage.Proposal, DealStage.Proposal, DealStage.Proposal,
            DealStage.Negotiation, DealStage.Negotiation, DealStage.Negotiation,
            DealStage.Won, DealStage.Won, DealStage.Won, DealStage.Won, DealStage.Won, DealStage.Won, DealStage.Won, DealStage.Won, DealStage.Won,
            DealStage.Lost, DealStage.Lost, DealStage.Lost, DealStage.Lost, DealStage.Lost,
        };
        var probability = new Dictionary<DealStage, int>
        {
            [DealStage.Lead] = 10, [DealStage.Qualified] = 25, [DealStage.Proposal] = 50, [DealStage.Negotiation] = 75, [DealStage.Won] = 100, [DealStage.Lost] = 0,
        };
        var deals = new List<Deal>();
        for (var i = 0; i < stagePlan.Length; i++)
        {
            var legacy = stagePlan[i];
            var stage = PipelineSupport.FindByLegacy(pipeline, legacy)!;
            var contact = contacts[i % contacts.Count];
            var created = now.AddDays(-random.Next(10, 175));
            var closed = legacy is DealStage.Won or DealStage.Lost ? created.AddDays(random.Next(3, 9)) : created.AddDays(random.Next(0, 9));
            if (closed > now) closed = now.AddDays(-1);
            var deal = new Deal
            {
                CompanyId = company.Id, ContactId = contact.Id, Title = DealTitles[i % DealTitles.Length], Currency = "TJS",
                Value = random.Next(6, 240) * 500m, Stage = legacy, Probability = probability[legacy], PipelineId = pipeline.Id, StageId = stage.Id,
                LostReason = legacy == DealStage.Lost ? LostReasons[i % LostReasons.Length] : null,
                ExpectedCloseDate = legacy is DealStage.Won or DealStage.Lost ? closed : now.AddDays(random.Next(5, 60)),
                OwnerId = contact.OwnerId, CreatedAt = created, UpdatedAt = closed,
            };
            db.Deals.Add(deal);
            deals.Add(deal);
        }

        // Tasks: some overdue, some today, some later; a third done.
        var assignees = staff.Append(owner).ToList();
        var tasks = 0;
        for (var i = 0; i < 28; i++)
        {
            var deal = deals[i % deals.Count];
            var status = i % 3 == 0 ? TaskItemStatus.Completed : i % 3 == 1 ? TaskItemStatus.InProgress : TaskItemStatus.Todo;
            db.Tasks.Add(new TaskItem
            {
                CompanyId = company.Id, Title = TaskTitles[i % TaskTitles.Length], Description = $"Аз рӯи «{deal.Title}».",
                Priority = (TaskPriority)(i % 4), Status = status, AssignedTo = assignees[i % assignees.Count].Id,
                DueDate = now.Date.AddDays(random.Next(-6, 15)).AddHours(9 + i % 8), DealId = deal.Id, ContactId = deal.ContactId,
                CreatedAt = now.AddDays(-random.Next(1, 30)),
            });
            tasks++;
        }

        // Invoices: every won deal is invoiced (mostly paid), plus a few proposals with sent / overdue / draft invoices.
        var invoices = 0;
        var payments = 0;
        var invoiceDeals = deals.Where(d => d.Stage == DealStage.Won).Concat(deals.Where(d => d.Stage is DealStage.Proposal or DealStage.Negotiation)).ToList();
        foreach (var deal in invoiceDeals)
        {
            invoices++;
            var won = deal.Stage == DealStage.Won;
            var issued = won ? deal.UpdatedAt : now.AddDays(-random.Next(2, 40));
            var status = won
                ? (invoices % 5 == 0 ? InvoiceStatus.Sent : InvoiceStatus.Paid)
                : invoices % 3 == 0 ? InvoiceStatus.Overdue : invoices % 3 == 1 ? InvoiceStatus.Sent : InvoiceStatus.Draft;
            var invoice = new Invoice
            {
                CompanyId = company.Id, DealId = deal.Id, ContactId = deal.ContactId, InvoiceNumber = $"{InvoicePrefix}{invoices:0000}",
                Amount = deal.Value, Currency = "TJS", Status = status, IssueDate = issued,
                DueDate = status == InvoiceStatus.Overdue ? now.AddDays(-random.Next(3, 20)) : issued.AddDays(14),
                CreatedAt = issued, UpdatedAt = issued,
            };
            db.Invoices.Add(invoice);
            if (status == InvoiceStatus.Paid)
            {
                db.Payments.Add(new Payment
                {
                    CompanyId = company.Id, InvoiceId = invoice.Id, Amount = invoice.Amount, Method = (PaymentMethod)(invoices % 3),
                    PaidAt = Min(issued.AddDays(random.Next(1, 10)), now),
                });
                payments++;
            }
            else if (status == InvoiceStatus.Sent && invoices % 2 == 0)
            {
                db.Payments.Add(new Payment
                {
                    CompanyId = company.Id, InvoiceId = invoice.Id, Amount = Math.Round(invoice.Amount * 0.4m), Method = PaymentMethod.BankTransfer,
                    PaidAt = now.AddDays(-1), Notes = "Пешпардохт 40%",
                });
                payments++;
            }
        }

        // Chats on every channel, attached to the demo channel account (not a real bot / page / number).
        var channels = new[]
        {
            CommunicationChannel.Telegram, CommunicationChannel.Telegram, CommunicationChannel.Telegram, CommunicationChannel.Telegram, CommunicationChannel.Telegram,
            CommunicationChannel.Instagram, CommunicationChannel.Instagram, CommunicationChannel.Instagram, CommunicationChannel.Instagram,
            CommunicationChannel.Whatsapp, CommunicationChannel.Whatsapp, CommunicationChannel.Whatsapp,
            CommunicationChannel.Email, CommunicationChannel.Email, CommunicationChannel.Sms, CommunicationChannel.Sms,
        };
        var conversations = 0;
        var messages = 0;
        for (var i = 0; i < channels.Length; i++)
        {
            var contact = contacts[i];
            var channel = channels[i];
            var thread = Threads[i % Threads.Length];
            var conversation = new Conversation
            {
                CompanyId = company.Id, ContactId = contact.Id, Channel = channel, ChannelAccountId = ChannelAccount,
                ExternalThreadId = channel == CommunicationChannel.Email ? contact.Email! : $"{ChannelAccount}:{contact.Id}",
                ExternalDisplayName = $"{contact.FirstName} {contact.LastName}",
                ExternalUsername = channel is CommunicationChannel.Telegram or CommunicationChannel.Instagram ? $"demo_{i + 1}" : null,
                AssignedUserId = i % 3 == 0 ? null : sellers[i % sellers.Count].Id,
                ProfileFetchedAt = now, CreatedAt = now.AddDays(-(i + 1)),
            };
            db.Conversations.Add(conversation);
            conversations++;

            var at = now.AddDays(-(i % 6)).AddHours(-(i * 3 % 20)).AddMinutes(-thread.Length * 7);
            Communication? last = null;
            foreach (var (inbound, text) in thread)
            {
                at = at.AddMinutes(random.Next(2, 40));
                last = new Communication
                {
                    CompanyId = company.Id, ContactId = contact.Id, ConversationId = conversation.Id, Channel = channel,
                    Direction = inbound ? CommunicationDirection.Inbound : CommunicationDirection.Outbound,
                    Content = channel == CommunicationChannel.Email ? $"Дархост\n\n{text}" : text,
                    Subject = channel == CommunicationChannel.Email ? "Дархост" : null,
                    Status = inbound ? CommunicationStatus.Received : CommunicationStatus.Delivered,
                    Timestamp = at, SenderUserId = inbound ? null : conversation.AssignedUserId ?? owner.Id,
                };
                db.Communications.Add(last);
                messages++;
            }

            conversation.LastMessageId = last!.Id;
            conversation.LastMessageAt = last.Timestamp;
            conversation.LastMessagePreview = last.Content.Length > 120 ? last.Content[..120] : last.Content;
        }

        // Meetings: a few done, most coming up over the next two weeks.
        var meetings = 0;
        for (var i = 0; i < 10; i++)
        {
            var deal = deals[(i * 3) % deals.Count];
            var start = now.Date.AddDays(i < 3 ? -(i + 1) : i - 2).AddHours(10 + i % 6);
            db.Meetings.Add(new Meeting
            {
                CompanyId = company.Id, ContactId = deal.ContactId, DealId = deal.Id, Title = $"Вохӯрӣ: {deal.Title}",
                StartAt = start, EndAt = start.AddMinutes(45), Location = branches[i % branches.Count].City,
                OrganizerId = sellers[i % sellers.Count].Id, AttendeeUserIds = [sellers[(i + 1) % sellers.Count].Id],
                Status = i < 3 ? MeetingStatus.Completed : MeetingStatus.Scheduled,
            });
            meetings++;
        }

        await db.SaveChangesAsync(ct);
        return new DemoSeedResult(branches.Count, staff.Count, contacts.Count, deals.Count, tasks, invoices, payments, conversations, messages, meetings,
            staff.Select(s => s.Email).ToList(), password);
    }

    // Deletes only what SeedAsync created (tagged contacts and everything attached to them, @demo.test staff,
    // DEMO- invoices). Branches are kept: real users may have been moved into them since.
    public async Task<DemoRemoveResult> RemoveAsync(string? companyId, CancellationToken ct = default)
    {
        EnsureDevelopment();
        var company = await ResolveCompanyAsync(companyId, ct);
        var cid = company.Id;

        var contactIds = await db.Contacts.IgnoreQueryFilters().Where(c => c.CompanyId == cid && c.Tags.Contains(Tag)).Select(c => c.Id).ToListAsync(ct);
        var dealIds = await db.Deals.IgnoreQueryFilters().Where(d => d.CompanyId == cid && contactIds.Contains(d.ContactId)).Select(d => d.Id).ToListAsync(ct);
        var userIds = await db.Users.IgnoreQueryFilters().Where(u => u.CompanyId == cid && u.Email.EndsWith("@" + EmailDomain)).Select(u => u.Id).ToListAsync(ct);
        var conversationIds = await db.Conversations.IgnoreQueryFilters()
            .Where(c => c.CompanyId == cid && (c.ChannelAccountId == ChannelAccount || (c.ContactId != null && contactIds.Contains(c.ContactId))))
            .Select(c => c.Id).ToListAsync(ct);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var messages = await db.Communications.IgnoreQueryFilters()
            .Where(m => m.CompanyId == cid && ((m.ConversationId != null && conversationIds.Contains(m.ConversationId)) || (m.ContactId != null && contactIds.Contains(m.ContactId))))
            .ExecuteDeleteAsync(ct);
        await db.Notifications.IgnoreQueryFilters()
            .Where(n => n.CompanyId == cid && (userIds.Contains(n.UserId) || (n.RelatedEntityId != null && (conversationIds.Contains(n.RelatedEntityId) || dealIds.Contains(n.RelatedEntityId)))))
            .ExecuteDeleteAsync(ct);
        var conversations = await db.Conversations.IgnoreQueryFilters().Where(c => conversationIds.Contains(c.Id)).ExecuteDeleteAsync(ct);

        var invoiceIds = await db.Invoices.IgnoreQueryFilters()
            .Where(i => i.CompanyId == cid && (i.InvoiceNumber.StartsWith(InvoicePrefix) || contactIds.Contains(i.ContactId)))
            .Select(i => i.Id).ToListAsync(ct);
        await db.Payments.IgnoreQueryFilters().Where(p => invoiceIds.Contains(p.InvoiceId)).ExecuteDeleteAsync(ct);
        var invoices = await db.Invoices.IgnoreQueryFilters().Where(i => invoiceIds.Contains(i.Id)).ExecuteDeleteAsync(ct);

        var meetings = await db.Meetings.IgnoreQueryFilters()
            .Where(m => m.CompanyId == cid && ((m.ContactId != null && contactIds.Contains(m.ContactId)) || (m.DealId != null && dealIds.Contains(m.DealId))))
            .ExecuteDeleteAsync(ct);
        var tasks = await db.Tasks.IgnoreQueryFilters()
            .Where(t => t.CompanyId == cid && ((t.ContactId != null && contactIds.Contains(t.ContactId)) || (t.DealId != null && dealIds.Contains(t.DealId))))
            .ExecuteDeleteAsync(ct);
        var deals = await db.Deals.IgnoreQueryFilters().Where(d => dealIds.Contains(d.Id)).ExecuteDeleteAsync(ct);
        var contacts = await db.Contacts.IgnoreQueryFilters().Where(c => contactIds.Contains(c.Id)).ExecuteDeleteAsync(ct);

        // Demo staff may still be referenced by real records (an assignee, an owner): detach them first.
        await db.Conversations.IgnoreQueryFilters().Where(c => c.CompanyId == cid && c.AssignedUserId != null && userIds.Contains(c.AssignedUserId))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.AssignedUserId, (string?)null), ct);
        await db.Tasks.IgnoreQueryFilters().Where(t => t.CompanyId == cid && t.AssignedTo != null && userIds.Contains(t.AssignedTo))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.AssignedTo, (string?)null), ct);
        await db.Deals.IgnoreQueryFilters().Where(d => d.CompanyId == cid && d.OwnerId != null && userIds.Contains(d.OwnerId))
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.OwnerId, (string?)null), ct);
        await db.Contacts.IgnoreQueryFilters().Where(c => c.CompanyId == cid && c.OwnerId != null && userIds.Contains(c.OwnerId))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.OwnerId, (string?)null), ct);
        var users = await db.Users.IgnoreQueryFilters().Where(u => userIds.Contains(u.Id)).ExecuteDeleteAsync(ct);

        await transaction.CommitAsync(ct);
        return new DemoRemoveResult(users, contacts, deals, tasks, invoices, conversations, messages, meetings);
    }

    private async Task<List<Branch>> EnsureBranchesAsync(string companyId, CancellationToken ct)
    {
        var specs = new (string Name, string City, string Address, bool Hq)[]
        {
            ("Душанбе", "Душанбе", "хиёбони Рӯдакӣ 45", true),
            ("Хуҷанд", "Хуҷанд", "кӯчаи Ленин 112", false),
            ("Бохтар", "Бохтар", "кӯчаи Айнӣ 7", false),
        };
        var existing = await db.Branches.IgnoreQueryFilters().Where(b => b.CompanyId == companyId).ToListAsync(ct);
        var result = new List<Branch>();
        var hasHq = existing.Any(b => b.IsHeadquarters);
        foreach (var (name, city, address, hq) in specs)
        {
            var branch = existing.FirstOrDefault(b => b.Name == name);
            if (branch is null)
            {
                branch = new Branch { CompanyId = companyId, Name = name, City = city, Address = address, Country = "Тоҷикистон", IsHeadquarters = hq && !hasHq };
                db.Branches.Add(branch);
            }

            result.Add(branch);
        }

        return result;
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    private string Phone() => $"+992 {random.Next(90, 99)}{random.Next(0, 10)} {random.Next(10, 100)} {random.Next(10, 100)} {random.Next(10, 100)}";

    private void EnsureDevelopment()
    {
        if (!environment.IsDevelopment())
        {
            throw new InvalidOperationException("seed-demo is only available when ASPNETCORE_ENVIRONMENT=Development");
        }
    }

    private async Task<Company> ResolveCompanyAsync(string? companyId, CancellationToken ct)
    {
        var companies = db.Companies.IgnoreQueryFilters();
        if (!string.IsNullOrWhiteSpace(companyId))
        {
            return await companies.SingleOrDefaultAsync(c => c.Id == companyId, ct) ?? throw new InvalidOperationException("No company with that id");
        }

        var all = await companies.OrderBy(c => c.CreatedAt).Take(2).ToListAsync(ct);
        return all.Count == 1 ? all[0] : throw new InvalidOperationException("Pass --company <companyId> (there is not exactly one company)");
    }
}

// `dotnet run --project WebApi -- seed-demo --company <id> --out <file for the demo staff password>`
// `dotnet run --project WebApi -- seed-demo --company <id> --remove`
public static class DemoSeedCommand
{
    public const string Name = "seed-demo";

    public static bool IsRequested(string[] args) => args.Contains(Name, StringComparer.OrdinalIgnoreCase);

    public static async Task<int> RunAsync(WebApplication app, string[] args)
    {
        if (!app.Environment.IsDevelopment())
        {
            Console.Error.WriteLine($"{Name} is only available when ASPNETCORE_ENVIRONMENT=Development. Nothing was changed.");
            return 2;
        }

        var remove = args.Contains("--remove", StringComparer.OrdinalIgnoreCase);
        var outPath = ArgValue(args, "--out");
        if (!remove && string.IsNullOrWhiteSpace(outPath))
        {
            Console.Error.WriteLine("--out <file> is required: the demo staff password is written there and never printed.");
            return 2;
        }

        try
        {
            await using var scope = app.Services.CreateAsyncScope();
            var seeder = ActivatorUtilities.CreateInstance<DemoDataSeeder>(scope.ServiceProvider);
            if (remove)
            {
                var r = await seeder.RemoveAsync(ArgValue(args, "--company"));
                Console.WriteLine($"Removed demo data: {r.Contacts} contacts, {r.Deals} deals, {r.Tasks} tasks, {r.Invoices} invoices, " +
                                  $"{r.Conversations} chats ({r.Messages} messages), {r.Meetings} meetings, {r.Users} demo staff.");
                return 0;
            }

            var s = await seeder.SeedAsync(ArgValue(args, "--company"));
            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath!));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(outPath!,
                "# Demo staff (seed-demo). All share one password.\n" +
                string.Join("\n", s.UserEmails.Select(e => $"DEMO_USER={e}")) + $"\nDEMO_PASSWORD={s.UserPassword}\n");
            Console.WriteLine($"Seeded: {s.Branches} branches, {s.Users} staff, {s.Contacts} contacts, {s.Deals} deals, {s.Tasks} tasks, " +
                              $"{s.Invoices} invoices ({s.Payments} payments), {s.Conversations} chats ({s.Messages} messages), {s.Meetings} meetings. " +
                              $"Staff sign-in written to {outPath}.");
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
