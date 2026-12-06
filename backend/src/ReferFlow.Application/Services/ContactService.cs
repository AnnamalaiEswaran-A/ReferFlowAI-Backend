using Microsoft.EntityFrameworkCore;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Domain.Entities;
using ReferFlow.Domain.Exceptions;

namespace ReferFlow.Application.Services;

public interface IContactService
{
    Task<PagedResult<ContactDto>> GetContactsAsync(Guid userId, ContactFilterQuery query, CancellationToken ct = default);
    Task<ContactDto> CreateContactAsync(Guid userId, CreateContactRequest request, CancellationToken ct = default);
    Task<ContactDto> UpdateContactAsync(Guid userId, Guid contactId, UpdateContactRequest request, CancellationToken ct = default);
    Task DeleteContactAsync(Guid userId, Guid contactId, CancellationToken ct = default);
    Task<ApplicationContactDto> AttachToApplicationAsync(Guid userId, Guid applicationId, AttachContactToApplicationRequest request, CancellationToken ct = default);
    Task<ApplicationContactDto> UpdateApplicationContactStatusAsync(Guid userId, Guid applicationId, Guid contactId, UpdateApplicationContactStatusRequest request, CancellationToken ct = default);
}

public class ContactService : IContactService
{
    private readonly IApplicationDbContext _db;

    public ContactService(IApplicationDbContext db)
    {
        _db = db;
    }

    public async Task<PagedResult<ContactDto>> GetContactsAsync(Guid userId, ContactFilterQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);

        var q = _db.Contacts
            .AsNoTracking()
            .Include(c => c.ApplicationContacts)
            .Where(c => c.UserId == userId && !c.IsDeleted);

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim().ToLower();
            q = q.Where(c =>
                c.Name.ToLower().Contains(term) ||
                c.Email.ToLower().Contains(term) ||
                c.CompanyName.ToLower().Contains(term) ||
                (c.Designation != null && c.Designation.ToLower().Contains(term)));
        }

        if (!string.IsNullOrWhiteSpace(query.Company))
        {
            var comp = query.Company.Trim().ToLower();
            q = q.Where(c => c.CompanyName.ToLower().Contains(comp));
        }

        if (query.RelationshipType.HasValue)
            q = q.Where(c => c.RelationshipType == query.RelationshipType.Value);

        var total = await q.CountAsync(ct);
        var items = await q.OrderByDescending(c => c.CreatedAt).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);

        return new PagedResult<ContactDto>(items.Select(Map).ToList(), total, page, pageSize);
    }

    public async Task<ContactDto> CreateContactAsync(Guid userId, CreateContactRequest request, CancellationToken ct = default)
    {
        var emailLower = request.Email.Trim().ToLowerInvariant();
        var existing = await _db.Contacts.FirstOrDefaultAsync(c => c.UserId == userId && !c.IsDeleted && c.Email.ToLower() == emailLower, ct);
        if (existing is not null)
            throw new ConflictException($"Contact with email '{request.Email}' already exists.", "DUPLICATE_CONTACT_EMAIL");

        var normalizedCompany = JobService.NormalizeCompanyName(request.CompanyName);
        var company = await _db.Companies.FirstOrDefaultAsync(c => c.UserId == userId && c.NormalizedName == normalizedCompany, ct);
        if (company is null)
        {
            company = new Company { UserId = userId, Name = request.CompanyName.Trim(), NormalizedName = normalizedCompany };
            _db.Companies.Add(company);
        }

        var contact = new Contact
        {
            UserId = userId,
            CompanyId = company.Id,
            Name = request.Name.Trim(),
            Email = request.Email.Trim(),
            CompanyName = company.Name,
            Designation = request.Designation?.Trim(),
            LinkedInUrl = request.LinkedInUrl?.Trim(),
            ContactSource = request.ContactSource?.Trim(),
            RelationshipType = request.RelationshipType,
            Notes = request.Notes?.Trim()
        };

        _db.Contacts.Add(contact);
        await _db.SaveChangesAsync(ct);
        return Map(contact);
    }

    public async Task<ContactDto> UpdateContactAsync(Guid userId, Guid contactId, UpdateContactRequest request, CancellationToken ct = default)
    {
        var contact = await _db.Contacts
            .Include(c => c.ApplicationContacts)
            .FirstOrDefaultAsync(c => c.Id == contactId && c.UserId == userId && !c.IsDeleted, ct)
            ?? throw new NotFoundException("Contact", contactId);

        contact.Name = request.Name.Trim();
        contact.Email = request.Email.Trim();
        contact.CompanyName = request.CompanyName.Trim();
        contact.Designation = request.Designation?.Trim();
        contact.LinkedInUrl = request.LinkedInUrl?.Trim();
        contact.ContactSource = request.ContactSource?.Trim();
        contact.RelationshipType = request.RelationshipType;
        contact.Notes = request.Notes?.Trim();
        contact.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(ct);
        return Map(contact);
    }

    public async Task DeleteContactAsync(Guid userId, Guid contactId, CancellationToken ct = default)
    {
        var contact = await _db.Contacts.FirstOrDefaultAsync(c => c.Id == contactId && c.UserId == userId && !c.IsDeleted, ct)
            ?? throw new NotFoundException("Contact", contactId);

        contact.IsDeleted = true;
        contact.DeletedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    public async Task<ApplicationContactDto> AttachToApplicationAsync(Guid userId, Guid applicationId, AttachContactToApplicationRequest request, CancellationToken ct = default)
    {
        var app = await _db.Applications.FirstOrDefaultAsync(a => a.Id == applicationId && a.UserId == userId && !a.IsDeleted, ct)
            ?? throw new NotFoundException("Application", applicationId);

        var contact = await _db.Contacts.FirstOrDefaultAsync(c => c.Id == request.ContactId && c.UserId == userId && !c.IsDeleted, ct)
            ?? throw new NotFoundException("Contact", request.ContactId);

        var alreadyLinked = await _db.ApplicationContacts.AnyAsync(ac => ac.ApplicationId == applicationId && ac.ContactId == request.ContactId, ct);
        if (alreadyLinked)
            throw new ConflictException($"{contact.Name} is already linked to this application.", "DUPLICATE_APPLICATION_CONTACT");

        var link = new ApplicationContact
        {
            UserId = userId,
            ApplicationId = app.Id,
            ContactId = contact.Id,
            Contact = contact,
            OutreachStatus = request.InitialOutreachStatus,
            Notes = request.Notes?.Trim()
        };

        _db.ApplicationContacts.Add(link);
        app.LastActivityAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        return MapLink(link);
    }

    public async Task<ApplicationContactDto> UpdateApplicationContactStatusAsync(Guid userId, Guid applicationId, Guid contactId, UpdateApplicationContactStatusRequest request, CancellationToken ct = default)
    {
        var link = await _db.ApplicationContacts
            .Include(ac => ac.Contact)
            .FirstOrDefaultAsync(ac => ac.ApplicationId == applicationId && ac.ContactId == contactId && ac.UserId == userId, ct)
            ?? throw new NotFoundException("ApplicationContact", $"{applicationId}:{contactId}");

        link.OutreachStatus = request.OutreachStatus;
        if (request.Notes is not null)
            link.Notes = request.Notes.Trim();
        link.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(ct);
        return MapLink(link);
    }

    private static ContactDto Map(Contact c) => new(
        c.Id, c.Name, c.Email, c.CompanyName, c.Designation, c.LinkedInUrl,
        c.ContactSource, c.RelationshipType, c.Notes, c.ApplicationContacts.Count, c.CreatedAt);

    private static ApplicationContactDto MapLink(ApplicationContact ac) => new(
        ac.Id, ac.ApplicationId, ac.ContactId, ac.Contact.Name, ac.Contact.Email,
        ac.Contact.Designation, ac.Contact.CompanyName, ac.Contact.RelationshipType,
        ac.OutreachStatus, ac.LastContactedAt, ac.LastRepliedAt, ac.Notes);
}
