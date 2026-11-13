using BusinessOS.Domain.Enums;

namespace BusinessOS.Application.Constants;

// System roles seeded into every company (IRoleSeedingService at registration; existing companies by the
// RoleDefaultsV2 migration). Admins can still edit any role per module/action afterwards.
//
//   Owner / Admin : everything.
//   Manager       : runs the team. Works every CRM and inbox module (create/update/delete) and reads reports;
//                   no billing, API keys, roles, webhooks or audit log.
//   Member        : Sales / Support / Employee ("agents"). Works their own customers: contacts, deals, tasks,
//                   calendar, files and the chats assigned to them (see Domain RoleScopes). No deletes, no
//                   finance beyond reading invoices, no admin areas.
//   ReadOnly      : reads the business data, changes nothing; no admin areas either.
public static class SystemRoles
{
    public const string Owner = "Owner";
    public const string Admin = "Admin";
    public const string Manager = "Manager";
    public const string Member = "Member";
    public const string ReadOnly = "ReadOnly";

    public static readonly IReadOnlyList<(string Name, string Description, bool FullAccess)> Defaults =
    [
        (Owner, "Full access to everything, including billing and ownership transfer", true),
        (Admin, "Full access to everything except ownership transfer", true),
        (Manager, "Runs the team: works every CRM and inbox module, reads reports; no billing or admin areas", false),
        (Member, "Sales / Support / Employee: works their own customers and the chats assigned to them", false),
        (ReadOnly, "Reads business data, changes nothing", false),
    ];

    private const string R = "read", C = "create", U = "update", D = "delete";
    private static readonly string[] Crud = [R, C, U, D];
    private static readonly string[] Work = [R, C, U];
    private static readonly string[] ReadOnlyAction = [R];

    // Self-service modules every signed-in user needs (own profile and notification settings, own sessions,
    // notifications, presence/search/user pickers, company info, feature flags).
    private static readonly Dictionary<string, string[]> SelfService = new()
    {
        ["profile"] = [R, U],
        ["notifications"] = [R, U],
        ["sessions"] = [R],
        ["users"] = [R],
        ["company"] = [R],
        ["settings"] = [R],
        ["organization"] = [R],
        ["dashboard"] = [R],
        ["analytics"] = [R],
        ["categories"] = [R],
        ["templates"] = [R],
    };

    private static readonly Dictionary<string, string[]> ManagerGrants = Merge(SelfService, new()
    {
        ["contacts"] = Crud, ["deals"] = Crud, ["tasks"] = Crud, ["calendar"] = Crud, ["files"] = Crud,
        ["communications"] = Crud, ["telegram"] = Crud, ["instagram"] = Crud, ["whatsapp"] = Crud, ["email"] = Crud,
        ["invoices"] = Crud, ["templates"] = Crud, ["activity"] = [R, C],
        ["ai"] = Work, ["products"] = ReadOnlyAction, ["contracts"] = ReadOnlyAction, ["expenses"] = ReadOnlyAction,
        ["categories"] = ReadOnlyAction,
    });

    private static readonly Dictionary<string, string[]> MemberGrants = Merge(SelfService, new()
    {
        ["contacts"] = Work, ["deals"] = Work, ["tasks"] = Work, ["calendar"] = Work, ["files"] = Work,
        ["communications"] = Work, ["telegram"] = Work, ["instagram"] = Work, ["whatsapp"] = Work, ["email"] = Work,
        ["activity"] = [R, C], ["ai"] = Work, ["invoices"] = ReadOnlyAction, ["products"] = ReadOnlyAction,
    });

    private static readonly Dictionary<string, string[]> ReadOnlyGrants = Merge(SelfService, new()
    {
        ["contacts"] = ReadOnlyAction, ["deals"] = ReadOnlyAction, ["tasks"] = ReadOnlyAction, ["calendar"] = ReadOnlyAction,
        ["files"] = ReadOnlyAction, ["communications"] = ReadOnlyAction, ["telegram"] = ReadOnlyAction,
        ["instagram"] = ReadOnlyAction, ["whatsapp"] = ReadOnlyAction, ["email"] = ReadOnlyAction,
        ["invoices"] = ReadOnlyAction, ["activity"] = ReadOnlyAction, ["products"] = ReadOnlyAction,
    });

    // Permission keys ("contacts.read") a non-full-access system role starts with.
    public static IReadOnlySet<string> DefaultPermissionKeys(string roleName)
    {
        var grants = roleName switch
        {
            Manager => ManagerGrants,
            Member => MemberGrants,
            ReadOnly => ReadOnlyGrants,
            _ => new Dictionary<string, string[]>(),
        };
        return grants.SelectMany(g => g.Value.Select(action => $"{g.Key}.{action}")).ToHashSet();
    }

    private static Dictionary<string, string[]> Merge(Dictionary<string, string[]> a, Dictionary<string, string[]> b)
    {
        var result = a.ToDictionary(kv => kv.Key, kv => kv.Value);
        foreach (var (module, actions) in b)
        {
            result[module] = result.TryGetValue(module, out var existing) ? existing.Union(actions).ToArray() : actions;
        }

        return result;
    }

    // Legacy Domain.Enums.Role -> seeded system role name. Sales/Support/Employee collapse onto "Member".
    public static string ForLegacyRole(Role role) => role switch
    {
        Role.Owner => Owner,
        Role.Admin => Admin,
        Role.Manager => Manager,
        Role.ReadOnly => ReadOnly,
        _ => Member,
    };
}
