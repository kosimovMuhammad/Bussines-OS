using BusinessOS.Application.ViewModels.Communications;

namespace BusinessOS.Application.Services;

public interface IConversationsService
{
    Task<ConversationPageDto> ListAsync(string companyId, string userId, QueryConversationsRequest query, CancellationToken cancellationToken = default);
    Task<ConversationDto> GetAsync(string companyId, string userId, string conversationId, CancellationToken cancellationToken = default);
    Task<MessagePageDto> ListMessagesAsync(string companyId, string userId, string conversationId, string? before, int limit, CancellationToken cancellationToken = default);
    Task<ConversationReadResultDto> MarkReadAsync(string companyId, string userId, string conversationId, MarkConversationReadRequest request, CancellationToken cancellationToken = default);
    Task<ConversationDto> UpdateAsync(string companyId, string userId, string conversationId, UpdateConversationRequest request, Domain.Enums.Role role = Domain.Enums.Role.ReadOnly, CancellationToken cancellationToken = default);
    Task<ConversationDto> OpenAsync(string companyId, string userId, OpenConversationRequest request, CancellationToken cancellationToken = default);
    Task<UnreadCountsDto> GetUnreadCountsAsync(string companyId, string userId, CancellationToken cancellationToken = default);
}
