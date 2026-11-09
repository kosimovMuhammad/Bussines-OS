using BusinessOS.Application.ViewModels;
using BusinessOS.Application.ViewModels.Activity;
using BusinessOS.Application.ViewModels.Contacts;
using BusinessOS.Domain.Enums;

namespace BusinessOS.Application.Services;

public interface IContactsService
{
    Task<PagedResult<ContactDto>> ListAsync(string companyId, QueryContactsRequest query, CancellationToken cancellationToken = default);
    Task<ContactDetailDto> GetAsync(string companyId, string id, CancellationToken cancellationToken = default);

    // Phase 6: upgraded from a Communications-only feed to a merged ActivityLog +
    // Communications timeline (see IActivityLogService.GetContactTimelineAsync) - same
    // route, richer payload.
    Task<IReadOnlyList<TimelineEventDto>> GetTimelineAsync(string companyId, string id, CancellationToken cancellationToken = default);

    Task<ContactDto> CreateAsync(string companyId, CreateContactRequest request, Role callerRole, string? callerBranchId, CancellationToken cancellationToken = default);
    Task<ContactDto> UpdateAsync(string companyId, string id, UpdateContactRequest request, Role callerRole, CancellationToken cancellationToken = default);
    Task RemoveAsync(string companyId, string id, CancellationToken cancellationToken = default);

    Task<BulkOperationResult> BulkUpdateAsync(string companyId, IReadOnlyList<string> ids, UpdateContactRequest patch, Role callerRole, IReadOnlyDictionary<string, string>? rowVersions = null, CancellationToken cancellationToken = default);
    Task<BulkOperationResult> BulkDeleteAsync(string companyId, IReadOnlyList<string> ids, CancellationToken cancellationToken = default);

    Task<string> ExportCsvAsync(string companyId, CancellationToken cancellationToken = default);
    Task<ImportResultDto> ImportCsvAsync(string companyId, string csvContent, CancellationToken cancellationToken = default);
}
