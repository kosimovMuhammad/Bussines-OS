using BusinessOS.Application.Abstraction;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

// "May this user see this conversation?" for code that runs OUTSIDE an HTTP request (SignalR hub methods), where the
// tenant context that drives DataContext's query filters is not available. It restates exactly the same rule as
// DataContext.ApplyConversationFilter, with explicit parameters:
//   * the conversation must belong to the caller's company,
//   * no contact (unlinked chat)  -> Owner and Admin only,
//   * with a contact              -> Owner, or the contact has no branch, or it is the caller's branch.
public interface IConversationAccess
{
    // userId is required for agents (Sales/Support/Employee): they only see chats assigned to them or unassigned.
    Task<bool> CanAccessAsync(string companyId, Role role, string? branchId, string conversationId, CancellationToken cancellationToken = default, string? userId = null);
}

public class ConversationAccess(IAppDbContext db) : IConversationAccess
{
    public async Task<bool> CanAccessAsync(string companyId, Role role, string? branchId, string conversationId, CancellationToken cancellationToken = default, string? userId = null)
    {
        var conversation = await db.Conversations.IgnoreQueryFilters()
            .Where(c => c.Id == conversationId && c.CompanyId == companyId)
            .Select(c => new { c.ContactId, c.AssignedUserId })
            .FirstOrDefaultAsync(cancellationToken);
        if (conversation is null)
        {
            return false;
        }

        // Agents: only their own chats and the unassigned queue (RoleScopes).
        if (role.IsAgent() && conversation.AssignedUserId is not null && conversation.AssignedUserId != userId)
        {
            return false;
        }

        if (conversation.ContactId is null)
        {
            return role is Role.Owner or Role.Admin;
        }

        if (role == Role.Owner)
        {
            return true;
        }

        var contactBranch = await db.Contacts.IgnoreQueryFilters()
            .Where(c => c.Id == conversation.ContactId && c.CompanyId == companyId)
            .Select(c => c.BranchId)
            .FirstOrDefaultAsync(cancellationToken);
        return contactBranch is null || contactBranch == branchId;
    }
}
