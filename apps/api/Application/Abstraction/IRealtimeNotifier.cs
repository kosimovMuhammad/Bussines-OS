using BusinessOS.Application.ViewModels.Communications;

namespace BusinessOS.Application.Abstraction;

// Pushes new-message events to connected clients over SignalR (see MessagingHub) so the
// frontend doesn't need to poll/refresh to see an inbound or outbound message land. branchId
// mirrors DataContext's branch query filter exactly: null reaches every connected client for
// the company (unassigned contact - visible to all branches), non-null reaches only Owner-role
// connections plus that specific branch's connections.
public interface IRealtimeNotifier
{
    Task NotifyNewCommunicationAsync(string companyId, string? branchId, CommunicationDto communication, CancellationToken cancellationToken = default);

    // For a message in a conversation with NO contact yet (unlinked chat). Such conversations are
    // company-level, not branch-scoped: only Owner and Admin may see them (see
    // DataContext.ApplyConversationFilter), so the event must not reach every connected client.
    Task NotifyCompanyLevelCommunicationAsync(string companyId, CommunicationDto communication, CancellationToken cancellationToken = default);

    Task PublishAsync(ChatEvent chatEvent, CancellationToken cancellationToken = default);

    // To every open connection of ONE user (their other tabs/devices) - e.g. their unread counters changed.
    Task PublishToUserAsync(string companyId, string userId, string eventName, object payload, CancellationToken cancellationToken = default, string? excludeConnectionId = null);

    // To exactly one connection (call signaling: after a call is answered, offers/answers/candidates go to the tab that answered).
    Task PublishToConnectionAsync(string connectionId, string eventName, object payload, CancellationToken cancellationToken = default);

    // To the people who have this conversation OPEN (they joined its group via JoinConversation): typing, read receipts.
    // excludeConnectionId = the sender's own connection (it already knows).
    Task PublishToConversationAsync(string companyId, string conversationId, string eventName, object payload, string? excludeConnectionId = null, CancellationToken cancellationToken = default);
}

// A chat event for the conversation list / open chat (names: MessageCreated, MessageUpdated, MessageDeleted,
// ReactionChanged, MessagePinned, ConversationUpdated, UnreadCountsChanged, ContactProfileUpdated, ...).
// Audience mirrors the visibility rules: CompanyLevel (unlinked chat) = Owner+Admin only; else BranchId null =
// everyone in the company, non-null = Owners + that branch.
// Agents (Sales/Support/Employee) are not in those groups: they get an event only for a chat assigned to them
// (AssignedUserId) or for an unassigned chat (the "agents" groups) - see RoleScopes.
public record ChatEvent(string CompanyId, string ConversationId, string? BranchId, bool CompanyLevel, string Name, object Payload, string? AssignedUserId = null);
