using Microsoft.EntityFrameworkCore;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Domain.Entities;
using ReferFlow.Domain.Enums;
using ReferFlow.Domain.Exceptions;

namespace ReferFlow.Application.Services;

public interface IJobService
{
    Task<PagedResult<JobDto>> GetJobsAsync(Guid userId, JobFilterQuery query, CancellationToken ct = default);
    Task<JobDto> GetJobByIdAsync(Guid userId, Guid jobId, CancellationToken ct = default);
    Task<JobDto> CreateJobAsync(Guid userId, CreateJobRequest request, CancellationToken ct = default);
    Task<JobDto> UpdateJobAsync(Guid userId, Guid jobId, UpdateJobRequest request, CancellationToken ct = default);
    Task DeleteJobAsync(Guid userId, Guid jobId, CancellationToken ct = default);
    Task<ImportJobResponse> ImportJobAsync(Guid userId, ImportJobRequest request, CancellationToken ct = default);
    Task<DiscoverJobsResponse> DiscoverWebJobsAsync(Guid userId, DiscoverJobsQuery query, CancellationToken ct = default);
    Task<BuildGoogleJobQueryResponse> BuildGoogleJobQueryAsync(Guid userId, string query, CancellationToken ct = default, List<string>? portals = null);
    Task<List<DiscoveredJobDto>> ImportCapturedJobsAsync(Guid userId, ImportCapturedJobsRequest request, CancellationToken ct = default);
}

public class JobService : IJobService
{
    private readonly IApplicationDbContext _db;
    private readonly IJobExtractionService _extractor;
    private readonly IJobDiscoveryService _discovery;
    private readonly IAIEmailService _ai;

    public JobService(IApplicationDbContext db, IJobExtractionService extractor, IJobDiscoveryService discovery, IAIEmailService ai)
    {
        _db = db;
        _extractor = extractor;
        _discovery = discovery;
        _ai = ai;
    }

    public async Task<PagedResult<JobDto>> GetJobsAsync(Guid userId, JobFilterQuery query, CancellationToken ct = default)
    {
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);

        var q = _db.Jobs
            .AsNoTracking()
            .Include(j => j.Applications.Where(a => !a.IsDeleted))
            .Where(j => j.UserId == userId && !j.IsDeleted);

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim().ToLower();
            q = q.Where(j =>
                j.Title.ToLower().Contains(term) ||
                j.CompanyName.ToLower().Contains(term) ||
                (j.ExternalJobId != null && j.ExternalJobId.ToLower().Contains(term)) ||
                (j.Location != null && j.Location.ToLower().Contains(term)));
        }

        if (!string.IsNullOrWhiteSpace(query.Company))
        {
            var comp = query.Company.Trim().ToLower();
            q = q.Where(j => j.CompanyName.ToLower().Contains(comp));
        }

        if (query.WorkMode.HasValue)
            q = q.Where(j => j.WorkMode == query.WorkMode.Value);

        if (query.EmploymentType.HasValue)
            q = q.Where(j => j.EmploymentType == query.EmploymentType.Value);

        var total = await q.CountAsync(ct);
        var items = await q
            .OrderByDescending(j => j.UpdatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        return new PagedResult<JobDto>(items.Select(Map).ToList(), total, page, pageSize);
    }

    public async Task<JobDto> GetJobByIdAsync(Guid userId, Guid jobId, CancellationToken ct = default)
    {
        var job = await _db.Jobs
            .AsNoTracking()
            .Include(j => j.Applications.Where(a => !a.IsDeleted))
            .FirstOrDefaultAsync(j => j.Id == jobId && j.UserId == userId && !j.IsDeleted, ct)
            ?? throw new NotFoundException("Job", jobId);

        return Map(job);
    }

    public async Task<JobDto> CreateJobAsync(Guid userId, CreateJobRequest request, CancellationToken ct = default)
    {
        var normalizedCompany = NormalizeCompanyName(request.CompanyName);

        // Duplicate detection: never treat company alone as unique!
        // Only treat as duplicate when ExternalJobId matches within same company, OR exact JobUrl matches.
        if (!string.IsNullOrWhiteSpace(request.ExternalJobId))
        {
            var extId = request.ExternalJobId.Trim();
            var dupById = await _db.Jobs.AnyAsync(j =>
                j.UserId == userId && !j.IsDeleted &&
                j.Company.NormalizedName == normalizedCompany &&
                j.ExternalJobId != null && j.ExternalJobId.ToLower() == extId.ToLower(), ct);

            if (dupById)
                throw new ConflictException($"Job '{extId}' at {request.CompanyName} already exists.", "DUPLICATE_JOB_ID");
        }

        if (!string.IsNullOrWhiteSpace(request.JobUrl))
        {
            var url = request.JobUrl.Trim().TrimEnd('/');
            var dupByUrl = await _db.Jobs.AnyAsync(j =>
                j.UserId == userId && !j.IsDeleted &&
                j.JobUrl != null && j.JobUrl.ToLower() == url.ToLower(), ct);

            if (dupByUrl)
                throw new ConflictException("A job with this exact URL is already tracked.", "DUPLICATE_JOB_URL");
        }

        var company = await _db.Companies.FirstOrDefaultAsync(c => c.UserId == userId && c.NormalizedName == normalizedCompany, ct);
        if (company is null)
        {
            company = new Company
            {
                UserId = userId,
                Name = request.CompanyName.Trim(),
                NormalizedName = normalizedCompany,
                CareersUrl = request.CareersUrl?.Trim()
            };
            _db.Companies.Add(company);
        }
        else if (string.IsNullOrWhiteSpace(company.CareersUrl) && !string.IsNullOrWhiteSpace(request.CareersUrl))
        {
            company.CareersUrl = request.CareersUrl.Trim();
        }

        var job = new Job
        {
            UserId = userId,
            CompanyId = company.Id,
            Company = company,
            CompanyName = company.Name,
            Title = request.Title.Trim(),
            ExternalJobId = request.ExternalJobId?.Trim(),
            JobPlatform = request.JobPlatform?.Trim(),
            JobUrl = request.JobUrl?.Trim().TrimEnd('/'),
            CareersUrl = request.CareersUrl?.Trim(),
            Description = request.Description.Trim(),
            RequiredSkills = request.RequiredSkills?.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? new(),
            ExperienceRequirement = request.ExperienceRequirement?.Trim(),
            Location = request.Location?.Trim(),
            WorkMode = request.WorkMode,
            EmploymentType = request.EmploymentType,
            SalaryRange = request.SalaryRange?.Trim(),
            ApplicationDeadline = request.ApplicationDeadline?.ToUniversalTime(),
            PersonalNotes = request.PersonalNotes?.Trim(),
            SourceMethod = request.SourceMethod
        };

        _db.Jobs.Add(job);

        if (request.CreateApplicationAutomatically)
        {
            var app = new Domain.Entities.Application
            {
                UserId = userId,
                JobId = job.Id,
                Status = ApplicationStatus.Draft,
                LastActivityAt = DateTime.UtcNow
            };
            _db.Applications.Add(app);
            _db.ApplicationStatusHistory.Add(new ApplicationStatusHistory
            {
                UserId = userId,
                ApplicationId = app.Id,
                FromStatus = null,
                ToStatus = ApplicationStatus.Draft,
                Reason = "Application created from job opportunity"
            });
            job.Applications.Add(app);
        }

        _db.ActivityLogs.Add(new ActivityLog
        {
            UserId = userId,
            Action = "JobCreated",
            EntityType = nameof(Job),
            EntityId = job.Id
        });

        await _db.SaveChangesAsync(ct);
        return Map(job);
    }

    public async Task<JobDto> UpdateJobAsync(Guid userId, Guid jobId, UpdateJobRequest request, CancellationToken ct = default)
    {
        var job = await _db.Jobs
            .Include(j => j.Applications.Where(a => !a.IsDeleted))
            .FirstOrDefaultAsync(j => j.Id == jobId && j.UserId == userId && !j.IsDeleted, ct)
            ?? throw new NotFoundException("Job", jobId);

        var normalizedCompany = NormalizeCompanyName(request.CompanyName);
        if (job.CompanyName != request.CompanyName.Trim())
        {
            var company = await _db.Companies.FirstOrDefaultAsync(c => c.UserId == userId && c.NormalizedName == normalizedCompany, ct);
            if (company is null)
            {
                company = new Company { UserId = userId, Name = request.CompanyName.Trim(), NormalizedName = normalizedCompany };
                _db.Companies.Add(company);
            }
            job.CompanyId = company.Id;
            job.CompanyName = company.Name;
        }

        job.Title = request.Title.Trim();
        job.ExternalJobId = request.ExternalJobId?.Trim();
        job.JobPlatform = request.JobPlatform?.Trim();
        job.JobUrl = request.JobUrl?.Trim();
        job.CareersUrl = request.CareersUrl?.Trim();
        job.Description = request.Description.Trim();
        job.RequiredSkills = request.RequiredSkills?.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? new();
        job.ExperienceRequirement = request.ExperienceRequirement?.Trim();
        job.Location = request.Location?.Trim();
        job.WorkMode = request.WorkMode;
        job.EmploymentType = request.EmploymentType;
        job.SalaryRange = request.SalaryRange?.Trim();
        job.ApplicationDeadline = request.ApplicationDeadline?.ToUniversalTime();
        job.PersonalNotes = request.PersonalNotes?.Trim();
        job.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(ct);
        return Map(job);
    }

    public async Task DeleteJobAsync(Guid userId, Guid jobId, CancellationToken ct = default)
    {
        var job = await _db.Jobs.FirstOrDefaultAsync(j => j.Id == jobId && j.UserId == userId && !j.IsDeleted, ct)
            ?? throw new NotFoundException("Job", jobId);

        job.IsDeleted = true;
        job.DeletedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    public async Task<ImportJobResponse> ImportJobAsync(Guid userId, ImportJobRequest request, CancellationToken ct = default)
    {
        JobExtractionResult extracted = request.Method switch
        {
            JobSourceMethod.JobUrl when !string.IsNullOrWhiteSpace(request.JobUrl) =>
                await _extractor.ExtractFromUrlAsync(request.JobUrl.Trim(), ct),
            JobSourceMethod.JobId when !string.IsNullOrWhiteSpace(request.ExternalJobId) =>
                await _extractor.LookupByJobIdAsync(request.ExternalJobId.Trim(), request.JobPlatform ?? "Company Careers", request.CareersUrl, ct),
            _ => throw new DomainException("Provide a valid Job URL or Job ID for import.", "INVALID_IMPORT_REQUEST")
        };

        var draft = new CreateJobRequest(
            CompanyName: extracted.CompanyName ?? string.Empty,
            Title: extracted.Title ?? string.Empty,
            ExternalJobId: extracted.ExternalJobId ?? request.ExternalJobId,
            JobPlatform: extracted.JobPlatform ?? request.JobPlatform,
            JobUrl: extracted.JobUrl ?? request.JobUrl,
            CareersUrl: request.CareersUrl,
            Description: extracted.Description ?? string.Empty,
            RequiredSkills: extracted.RequiredSkills,
            ExperienceRequirement: extracted.ExperienceRequirement,
            Location: extracted.Location,
            WorkMode: extracted.WorkMode,
            EmploymentType: extracted.EmploymentType,
            SourceMethod: request.Method,
            CreateApplicationAutomatically: true);

        if (!extracted.Succeeded || string.IsNullOrWhiteSpace(draft.CompanyName) || string.IsNullOrWhiteSpace(draft.Title) || string.IsNullOrWhiteSpace(draft.Description))
        {
            return new ImportJobResponse(false, extracted.Message ?? "Automatic extraction could not retrieve all required fields. Please review and complete manually.", null, draft, RequiresManualReview: true);
        }

        if (request.AutoSaveIfExtracted)
        {
            var created = await CreateJobAsync(userId, draft, ct);
            return new ImportJobResponse(true, extracted.Message ?? "Job extracted and saved.", created, draft, RequiresManualReview: false);
        }

        return new ImportJobResponse(true, extracted.Message ?? "Job metadata extracted. Review and confirm before saving.", null, draft, RequiresManualReview: false);
    }

    public async Task<DiscoverJobsResponse> DiscoverWebJobsAsync(Guid userId, DiscoverJobsQuery query, CancellationToken ct = default)
    {
        var aiOptions = await _ai.ResolveUserAiOptionsAsync(userId, ct);
        return await _discovery.SearchWebJobsAsync(query, aiOptions, ct);
    }

    public async Task<BuildGoogleJobQueryResponse> BuildGoogleJobQueryAsync(Guid userId, string query, CancellationToken ct = default, List<string>? portals = null)
    {
        var aiOptions = await _ai.ResolveUserAiOptionsAsync(userId, ct);
        return await _discovery.BuildGoogleJobQueryAsync(query, aiOptions, ct, portals);
    }

    public Task<List<DiscoveredJobDto>> ImportCapturedJobsAsync(Guid userId, ImportCapturedJobsRequest request, CancellationToken ct = default)
        => Task.FromResult(_discovery.ProcessCapturedJobs(request));

    public static string NormalizeCompanyName(string name) =>
        new string(name.Trim().ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    public static JobDto Map(Job j)
    {
        var activeApps = j.Applications.Where(a => !a.IsDeleted).OrderByDescending(a => a.LastActivityAt).ToList();
        return new(
            j.Id, j.CompanyId, j.CompanyName, j.Title, j.ExternalJobId, j.JobPlatform,
            j.JobUrl, j.CareersUrl, j.Description, j.RequiredSkills, j.ExperienceRequirement,
            j.Location, j.WorkMode, j.EmploymentType, j.SalaryRange, j.ApplicationDeadline,
            j.PersonalNotes, j.SourceMethod, activeApps.Count, activeApps.FirstOrDefault()?.Id,
            j.CreatedAt, j.UpdatedAt);
    }
}
