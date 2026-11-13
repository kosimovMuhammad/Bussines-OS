namespace BusinessOS.Domain.Enums;

// Who sees what in the inbox:
//   Owner                 - every chat of the company.
//   Admin, Manager,
//   ReadOnly              - every chat of their branch (and chats whose contact has no branch).
//   Sales, Support,
//   Employee ("agents")   - only chats assigned to them, plus the unassigned queue (so someone can pick a new
//                           chat up). A chat assigned to a colleague is invisible, exactly like one that does
//                           not exist.
// The same rule lives in DataContext's query filters (EF needs it inline) - keep both in step.
public static class RoleScopes
{
    public static bool IsAgent(this Role role) => role is Role.Sales or Role.Support or Role.Employee;

    public static bool IsAgent(this Role? role) => role is Role.Sales or Role.Support or Role.Employee;
}
