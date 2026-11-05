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
}
