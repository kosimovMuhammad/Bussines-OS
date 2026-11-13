using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Constants;
using BusinessOS.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

public class RoleSeedingService(IAppDbContext db) : IRoleSeedingService
{
    public async Task<IReadOnlyDictionary<string, RbacRole>> SeedDefaultRolesAsync(string companyId, CancellationToken cancellationToken = default)
    {
        var existingRoles = await db.Roles
            .Where(r => r.CompanyId == companyId)
            .ToDictionaryAsync(r => r.Name, cancellationToken);

        var missing = SystemRoles.Defaults.Where(d => !existingRoles.ContainsKey(d.Name)).ToList();
        if (missing.Count == 0)
        {
            return existingRoles;
        }

        var allPermissions = await db.Permissions.AsNoTracking().ToListAsync(cancellationToken);

        // Per-role defaults live in SystemRoles (the RoleDefaultsV2 migration applies the same matrix to
        // companies created before it).
        var allPermissionIds = allPermissions.Select(p => p.Id).ToList();

        foreach (var (name, description, fullAccess) in missing)
        {
            var role = new RbacRole
            {
                CompanyId = companyId,
                Name = name,
                Description = description,
                IsSystemRole = true,
            };
            db.Roles.Add(role);
            existingRoles[name] = role;

            var defaults = SystemRoles.DefaultPermissionKeys(name);
            var permissionIds = fullAccess
                ? allPermissionIds
                : allPermissions.Where(p => defaults.Contains(p.Key)).Select(p => p.Id).ToList();
            foreach (var permissionId in permissionIds)
            {
                db.RolePermissions.Add(new RolePermission
                {
                    RoleId = role.Id,
                    PermissionId = permissionId,
                    CompanyId = companyId,
                });
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return existingRoles;
    }
}
