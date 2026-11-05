using BusinessOS.Application.Abstraction;
using BusinessOS.Application.ViewModels.Communications;
using Microsoft.AspNetCore.SignalR;

namespace BusinessOS.Infrastructure.Realtime;

public class SignalRRealtimeNotifier(IHubContext<MessagingHub> hub) : IRealtimeNotifier
{
    private const string EventName = "newCommunication";

    public Task NotifyNewCommunicationAsync(string companyId, string? branchId, CommunicationDto communication, CancellationToken cancellationToken = default) =>
        branchId is null
            ? hub.Clients.Group(GroupNames.All(companyId)).SendAsync(EventName, communication, cancellationToken)
            : hub.Clients.Groups(GroupNames.Owners(companyId), GroupNames.Branch(companyId, branchId)).SendAsync(EventName, communication, cancellationToken);

    public Task NotifyCompanyLevelCommunicationAsync(string companyId, CommunicationDto communication, CancellationToken cancellationToken = default) =>
        hub.Clients.Groups(GroupNames.Owners(companyId), GroupNames.Admins(companyId)).SendAsync(EventName, communication, cancellationToken);

    public Task PublishToUserAsync(string companyId, string userId, string eventName, object payload, CancellationToken cancellationToken = default, string? excludeConnectionId = null) =>
        excludeConnectionId is null
            ? hub.Clients.Group(GroupNames.User(companyId, userId)).SendAsync(eventName, payload, cancellationToken)
            : hub.Clients.GroupExcept(GroupNames.User(companyId, userId), excludeConnectionId).SendAsync(eventName, payload, cancellationToken);

    public Task PublishToConnectionAsync(string connectionId, string eventName, object payload, CancellationToken cancellationToken = default) =>
        hub.Clients.Client(connectionId).SendAsync(eventName, payload, cancellationToken);

    public Task PublishToConversationAsync(string companyId, string conversationId, string eventName, object payload, string? excludeConnectionId = null, CancellationToken cancellationToken = default) =>
        excludeConnectionId is null
            ? hub.Clients.Group(GroupNames.Conversation(companyId, conversationId)).SendAsync(eventName, payload, cancellationToken)
            : hub.Clients.GroupExcept(GroupNames.Conversation(companyId, conversationId), excludeConnectionId).SendAsync(eventName, payload, cancellationToken);

    public Task PublishAsync(ChatEvent e, CancellationToken cancellationToken = default)
    {
        if (e.CompanyLevel)
        {
            return hub.Clients.Groups(GroupNames.Owners(e.CompanyId), GroupNames.Admins(e.CompanyId)).SendAsync(e.Name, e.Payload, cancellationToken);
        }

        return e.BranchId is null
            ? hub.Clients.Group(GroupNames.All(e.CompanyId)).SendAsync(e.Name, e.Payload, cancellationToken)
            : hub.Clients.Groups(GroupNames.Owners(e.CompanyId), GroupNames.Branch(e.CompanyId, e.BranchId)).SendAsync(e.Name, e.Payload, cancellationToken);
    }
}
