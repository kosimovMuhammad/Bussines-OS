using BusinessOS.Application.Abstraction;
using BusinessOS.Application.Configurations.Exceptions;
using BusinessOS.Application.ViewModels.Communications;
using BusinessOS.Domain.Entities;
using BusinessOS.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Application.Services;

public class CommunicationsService(IAppDbContext db, IRealtimeNotifier notifier) : ICommunicationsService
{
    public async Task<IReadOnlyList<CommunicationDto>> ListAsync(string companyId, QueryCommunicationsRequest query, CancellationToken cancellationToken = default)
    {
        var communications = db.Communications.Where(c => c.CompanyId == companyId).Include(c => c.Contact).Include(c => c.AiSummary).AsQueryable();

        if (!string.IsNullOrWhiteSpace(query.ContactId))
        {
            communications = communications.Where(c => c.ContactId == query.ContactId);
        }
        if (query.Channel is not null)
        {
            
            communications = communications.Where(c => c.Channel == query.Channel);
        }

        var items = await communications.OrderByDescending(c => c.Timestamp).ToListAsync(cancellationToken);
        return items.Select(ToDto).ToList();
    }

    public async Task<CommunicationDto> CreateNoteAsync(string companyId, CreateNoteRequest request, CancellationToken cancellationToken = default)
    {
        var contact = await db.Contacts.SingleOrDefaultAsync(c => c.Id == request.ContactId && c.CompanyId == companyId, cancellationToken)
            ?? throw new NotFoundException("Contact not found");

        var communication = new Communication
        {
            CompanyId = companyId,
            ContactId = request.ContactId,
            Channel = CommunicationChannel.ManualNote,
            Direction = request.Direction,
            Content = request.Content,
            Status = CommunicationStatus.Sent,
        };

        db.Communications.Add(communication);

        // Notes/calls: one 'manual' conversation per contact; saved in the same transaction as the note.
        var conversation = await ConversationWriter.FindOrAddAsync(
            db, companyId, CommunicationChannel.ManualNote, ConversationWriter.ManualAccount, contact.Id, contact.Id, adoptLegacy: false, cancellationToken);
        ConversationWriter.Record(conversation, communication);

        await db.SaveChangesAsync(cancellationToken);

        communication.Contact = contact;
        var dto = CommunicationDtoMapper.ToDto(communication, contact);
        await notifier.NotifyNewCommunicationAsync(companyId, contact.BranchId, dto, cancellationToken);
        return dto;
    }

    private static CommunicationDto ToDto(Communication c) => CommunicationDtoMapper.ToDto(c);
}
