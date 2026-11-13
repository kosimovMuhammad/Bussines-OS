using BusinessOS.Application.Constants;

namespace BusinessOS.Infrastructure.Migrations;

// Data-only part of RoleDefaultsV2: resets the permissions of the SYSTEM roles Manager / Member / ReadOnly of
// every existing company to the SystemRoles matrix (before it, Manager and Member were read-only everywhere,
// including API keys, billing and roles). Custom roles and per-user overrides are left untouched.
//   * Pure SQL with portable text, so the unit tests run the same statements on SQLite.
//   * Idempotent: delete + insert per role, so running it twice gives the same result.
public static class RoleDefaultsSql
{
    public static readonly string[] Roles = [SystemRoles.Manager, SystemRoles.Member, SystemRoles.ReadOnly];

    public static IReadOnlyList<string> Statements()
    {
        var statements = new List<string>();
        foreach (var role in Roles)
        {
            var keys = string.Join(", ", SystemRoles.DefaultPermissionKeys(role).OrderBy(k => k).Select(k => $"'{k}'"));
            statements.Add($"""
                DELETE FROM role_permissions
                WHERE "roleId" IN (SELECT r."id" FROM roles r WHERE r."isSystemRole" = TRUE AND r."name" = '{role}')
                """);
            statements.Add($"""
                INSERT INTO role_permissions ("roleId", "permissionId", "companyId", "createdAt")
                SELECT r."id", p."id", r."companyId", CURRENT_TIMESTAMP
                FROM roles r
                JOIN permissions p ON p."key" IN ({keys})
                WHERE r."isSystemRole" = TRUE AND r."name" = '{role}'
                """);
        }

        return statements;
    }
}
