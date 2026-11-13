using BusinessOS.Domain.Enums;

namespace BusinessOS.Application.Abstraction;

public interface ICurrentTenantContext
{
    string? CompanyId { get; }
    Role? Role { get; }
    string? BranchId { get; }

    // The signed-in user. Needed by the "agents see only their own chats" filter (see RoleScopes).
    string? UserId { get; }

    void Set(string companyId, Role role, string? branchId, string? userId = null);
}
