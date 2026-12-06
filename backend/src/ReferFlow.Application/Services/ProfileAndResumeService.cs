using Microsoft.EntityFrameworkCore;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Domain.Entities;
using ReferFlow.Domain.Exceptions;

namespace ReferFlow.Application.Services;

public interface IProfileService
{
    Task<UserProfileDto> GetProfileAsync(Guid userId, CancellationToken ct = default);
    Task<UserProfileDto> UpsertProfileAsync(Guid userId, UpsertUserProfileRequest request, CancellationToken ct = default);
}

public class ProfileService : IProfileService
{
    private readonly IApplicationDbContext _db;

    public ProfileService(IApplicationDbContext db)
    {
        _db = db;
    }

    public async Task<UserProfileDto> GetProfileAsync(Guid userId, CancellationToken ct = default)
    {
        var profile = await _db.UserProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId, ct);
        if (profile is null)
            throw new NotFoundException("UserProfile", userId);

        return Map(profile);
    }

    public async Task<UserProfileDto> UpsertProfileAsync(Guid userId, UpsertUserProfileRequest request, CancellationToken ct = default)
    {
        var profile = await _db.UserProfiles.FirstOrDefaultAsync(p => p.UserId == userId, ct);
        if (profile is null)
        {
            profile = new UserProfile { UserId = userId };
            _db.UserProfiles.Add(profile);
        }

        profile.FullName = request.FullName.Trim();
        profile.Headline = request.Headline.Trim();
        profile.CurrentDesignation = request.CurrentDesignation.Trim();
        profile.TotalExperienceYears = request.TotalExperienceYears;
        profile.CurrentCompany = request.CurrentCompany.Trim();
        profile.TechnicalSkills = request.TechnicalSkills.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        profile.PreferredRoles = request.PreferredRoles.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        profile.PreferredLocations = request.PreferredLocations.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        profile.ContactEmail = request.ContactEmail.Trim();
        profile.LinkedInUrl = request.LinkedInUrl?.Trim();
        profile.PortfolioUrl = request.PortfolioUrl?.Trim();
        profile.DefaultFollowUpIntervalDays = request.DefaultFollowUpIntervalDays;
        profile.TimeZoneId = string.IsNullOrWhiteSpace(request.TimeZoneId) ? "UTC" : request.TimeZoneId.Trim();
        profile.OnboardingCompleted = request.OnboardingCompleted;
        profile.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(ct);
        return Map(profile);
    }

    private static UserProfileDto Map(UserProfile p) => new(
        p.Id, p.UserId, p.FullName, p.Headline, p.CurrentDesignation,
        p.TotalExperienceYears, p.CurrentCompany, p.TechnicalSkills,
        p.PreferredRoles, p.PreferredLocations, p.ContactEmail,
        p.LinkedInUrl, p.PortfolioUrl, p.DefaultFollowUpIntervalDays,
        p.TimeZoneId, p.OnboardingCompleted);
}

public interface IResumeService
{
    Task<List<ResumeDto>> GetResumesAsync(Guid userId, CancellationToken ct = default);
    Task<ResumeDto> UploadResumeAsync(Guid userId, string title, Guid? existingResumeId, string fileName, string contentType, Stream fileStream, long sizeBytes, bool setAsDefault, CancellationToken ct = default);
    Task<ResumeVersionDto> UpdateResumeVersionDetailsAsync(Guid userId, Guid versionId, UpdateResumeVersionDetailsRequest request, CancellationToken ct = default);
    Task SetDefaultResumeAsync(Guid userId, Guid resumeId, CancellationToken ct = default);
    Task DeleteResumeAsync(Guid userId, Guid resumeId, CancellationToken ct = default);
    Task<(Stream Content, string FileName, string ContentType)> DownloadResumeVersionAsync(Guid userId, Guid versionId, CancellationToken ct = default);
    Task<ParsedProfileSuggestion> ExtractProfileFromVersionAsync(Guid userId, Guid versionId, CancellationToken ct = default);
    Task<TemporaryResumeDto> CreateTemporaryResumeAsync(Guid userId, CreateTemporaryResumeRequest request, CancellationToken ct = default);
}

public class ResumeService : IResumeService
{
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase) { ".pdf", ".docx", ".doc", ".txt", ".md" };
    private const long MaxFileSizeBytes = 10 * 1024 * 1024; // 10 MB

    private readonly IApplicationDbContext _db;
    private readonly IFileStorageService _storage;
    private readonly IResumeParserService _parser;
    private readonly ITemporaryResumeStore? _tempResumes;

    public ResumeService(IApplicationDbContext db, IFileStorageService storage, IResumeParserService parser, ITemporaryResumeStore? tempResumes = null)
    {
        _db = db;
        _storage = storage;
        _parser = parser;
        _tempResumes = tempResumes;
    }

    public async Task<List<ResumeDto>> GetResumesAsync(Guid userId, CancellationToken ct = default)
    {
        var resumes = await _db.Resumes
            .Include(r => r.Versions)
            .Where(r => r.UserId == userId && !r.IsDeleted)
            .OrderByDescending(r => r.IsDefault)
            .ThenByDescending(r => r.CreatedAt)
            .ToListAsync(ct);

        foreach (var r in resumes)
        {
            var latest = r.Versions.OrderByDescending(v => v.VersionNumber).FirstOrDefault();
            if (latest is not null && ResumeTextHealth.LooksCorruptOrLegacy(latest.ExtractedText, latest.FileName, latest.ExtractedSummary))
                await ResumeTextHealth.TryRefreshFromStorageAsync(latest, _db, _storage, _parser, ct);
        }

        return resumes.Select(r => Map(r)).ToList();
    }

    public async Task<ResumeDto> UploadResumeAsync(
        Guid userId,
        string title,
        Guid? existingResumeId,
        string fileName,
        string contentType,
        Stream fileStream,
        long sizeBytes,
        bool setAsDefault,
        CancellationToken ct = default)
    {
        if (sizeBytes <= 0 || sizeBytes > MaxFileSizeBytes)
            throw new DomainException("Resume file must be between 1 byte and 10 MB.", "INVALID_FILE_SIZE");

        var ext = Path.GetExtension(fileName);
        if (string.IsNullOrWhiteSpace(ext) || !AllowedExtensions.Contains(ext))
            throw new DomainException("Unsupported resume format. Allowed: PDF, DOCX, DOC, TXT, MD.", "UNSUPPORTED_FILE_TYPE");

        using var buffer = new MemoryStream();
        await fileStream.CopyToAsync(buffer, ct);
        buffer.Position = 0;

        var parsed = await _parser.ParseAsync(buffer, fileName, contentType, ct);
        buffer.Position = 0;

        var safeName = $"{Guid.NewGuid():N}{ext}";
        var storagePath = await _storage.SaveFileAsync(userId, "resumes", safeName, buffer, contentType, ct);

        Resume resume;
        if (existingResumeId.HasValue)
        {
            resume = await _db.Resumes
                .Include(r => r.Versions)
                .FirstOrDefaultAsync(r => r.Id == existingResumeId.Value && r.UserId == userId && !r.IsDeleted, ct)
                ?? throw new NotFoundException("Resume", existingResumeId.Value);

            foreach (var v in resume.Versions) v.IsActive = false;
        }
        else
        {
            resume = new Resume
            {
                UserId = userId,
                Title = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(fileName) : title.Trim(),
                IsDefault = setAsDefault || !await _db.Resumes.AnyAsync(r => r.UserId == userId && !r.IsDeleted, ct)
            };
            _db.Resumes.Add(resume);
        }

        if (setAsDefault)
        {
            var others = await _db.Resumes.Where(r => r.UserId == userId && r.Id != resume.Id && r.IsDefault).ToListAsync(ct);
            foreach (var o in others) o.IsDefault = false;
            resume.IsDefault = true;
        }

        var nextVersionNumber = resume.Versions.Any() ? resume.Versions.Max(v => v.VersionNumber) + 1 : 1;
        var version = new ResumeVersion
        {
            UserId = userId,
            ResumeId = resume.Id,
            VersionNumber = nextVersionNumber,
            FileName = Path.GetFileName(fileName),
            ContentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType,
            FileSizeBytes = sizeBytes,
            StoragePath = storagePath,
            ExtractedText = parsed.ExtractedText,
            ExtractedSkills = parsed.ExtractedSkills,
            ExtractedSummary = parsed.Summary,
            IsActive = true
        };

        _db.ResumeVersions.Add(version);
        resume.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        return Map(resume, parsed.SuggestedProfile);
    }

    public async Task<ParsedProfileSuggestion> ExtractProfileFromVersionAsync(Guid userId, Guid versionId, CancellationToken ct = default)
    {
        var version = await _db.ResumeVersions
            .FirstOrDefaultAsync(v => v.Id == versionId && v.UserId == userId, ct)
            ?? throw new NotFoundException("ResumeVersion", versionId);

        // Re-parse stored file bytes if previous upload had sparse, corrupt, or legacy PDF/DOCX extraction
        var refreshed = await ResumeTextHealth.TryRefreshFromStorageAsync(version, _db, _storage, _parser, ct);
        if (refreshed?.SuggestedProfile is not null)
            return refreshed.SuggestedProfile;

        return _parser.ExtractProfileSuggestion(version.ExtractedText, version.ExtractedSkills);
    }

    public async Task<TemporaryResumeDto> CreateTemporaryResumeAsync(Guid userId, CreateTemporaryResumeRequest request, CancellationToken ct = default)
    {
        if (_tempResumes is null)
            throw new DomainException("Temporary resume storage is not configured.", "TEMP_RESUME_UNAVAILABLE");

        var baseVersion = await _db.ResumeVersions.AsNoTracking()
            .FirstOrDefaultAsync(v => v.Id == request.BaseResumeVersionId && v.UserId == userId, ct)
            ?? throw new NotFoundException("ResumeVersion", request.BaseResumeVersionId);

        var entry = _tempResumes.Create(userId, baseVersion.Id, baseVersion.FileName, request.TailoredText, request.TailoredSummary);
        return new TemporaryResumeDto(entry.TempResumeId, entry.BaseResumeVersionId, entry.FileName, entry.ContentType, entry.Content.Length, entry.ExpiresAt);
    }

    public async Task<ResumeVersionDto> UpdateResumeVersionDetailsAsync(Guid userId, Guid versionId, UpdateResumeVersionDetailsRequest request, CancellationToken ct = default)
    {
        var version = await _db.ResumeVersions
            .FirstOrDefaultAsync(v => v.Id == versionId && v.UserId == userId, ct)
            ?? throw new NotFoundException("ResumeVersion", versionId);

        version.ExtractedText = request.ExtractedText ?? string.Empty;
        version.ExtractedSkills = request.ExtractedSkills.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        version.ExtractedSummary = request.ExtractedSummary;
        version.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(ct);
        return MapVersion(version);
    }

    public async Task SetDefaultResumeAsync(Guid userId, Guid resumeId, CancellationToken ct = default)
    {
        var resumes = await _db.Resumes.Where(r => r.UserId == userId && !r.IsDeleted).ToListAsync(ct);
        var target = resumes.FirstOrDefault(r => r.Id == resumeId) ?? throw new NotFoundException("Resume", resumeId);
        foreach (var r in resumes)
            r.IsDefault = r.Id == resumeId;

        await _db.SaveChangesAsync(ct);
    }

    public async Task DeleteResumeAsync(Guid userId, Guid resumeId, CancellationToken ct = default)
    {
        var resume = await _db.Resumes.FirstOrDefaultAsync(r => r.Id == resumeId && r.UserId == userId && !r.IsDeleted, ct)
            ?? throw new NotFoundException("Resume", resumeId);

        resume.IsDeleted = true;
        resume.DeletedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    public async Task<(Stream Content, string FileName, string ContentType)> DownloadResumeVersionAsync(Guid userId, Guid versionId, CancellationToken ct = default)
    {
        var version = await _db.ResumeVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == versionId && v.UserId == userId, ct)
            ?? throw new NotFoundException("ResumeVersion", versionId);

        var stream = await _storage.OpenReadAsync(version.StoragePath, ct)
            ?? throw new NotFoundException("ResumeFile", versionId);

        return (stream, version.FileName, version.ContentType);
    }

    private static ResumeDto Map(Resume r, ParsedProfileSuggestion? suggestedProfile = null) => new(
        r.Id,
        r.Title,
        r.IsDefault,
        r.CreatedAt,
        r.Versions.OrderByDescending(v => v.VersionNumber).Select(MapVersion).ToList(),
        suggestedProfile);

    private static ResumeVersionDto MapVersion(ResumeVersion v) => new(
        v.Id, v.ResumeId, v.VersionNumber, v.FileName, v.ContentType, v.FileSizeBytes,
        v.ExtractedText, v.ExtractedSkills, v.ExtractedSummary, v.IsActive, v.CreatedAt);
}

internal static class ResumeTextHealth
{
    public static bool LooksCorruptOrLegacy(string? text, string? fileName, string? summary = null)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Trim().Length < 80)
            return true;

        if (!string.IsNullOrWhiteSpace(summary) &&
            (summary.Contains('|') || summary.Contains('@') ||
             summary.Contains("Identity", StringComparison.Ordinal) ||
             summary.Contains("PROFESSIONAL SUMMARY", StringComparison.OrdinalIgnoreCase)))
            return true;

        if ((text.Contains("Identity", StringComparison.Ordinal) && text.Contains("Adobe", StringComparison.Ordinal)) ||
            text.Contains("endobj", StringComparison.Ordinal) ||
            text.Contains("endstream", StringComparison.Ordinal) ||
            text.Contains("/FlateDecode", StringComparison.Ordinal) ||
            text.Contains("/CIDInit", StringComparison.Ordinal) ||
            text.Contains("x\u009C", StringComparison.Ordinal))
            return true;

        var suspectCount = 0;
        var controlOrReplacementCount = 0;
        foreach (var ch in text)
        {
            if (ch == '\r' || ch == '\n' || ch == '\t' || ch == '\u00A0')
                continue;
            if (ch == '\uFFFD' || ch < 32 || (ch >= 127 && ch <= 159))
            {
                controlOrReplacementCount++;
                suspectCount++;
                continue;
            }
            if (ch > 126 && !IsAllowedTypographyChar(ch))
                suspectCount++;
        }

        if (controlOrReplacementCount >= 3)
            return true;
        if ((double)suspectCount / text.Length > 0.03)
            return true;

        // Legacy DOCX collapsed onto a single unbroken line
        if (text.Length > 450 && !text.Contains('\n'))
            return true;

        // Legacy PDF extraction where nearly every span/phrase was emitted onto its own line
        var isPdf = fileName is not null && fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
        if (isPdf && text.Length > 500)
        {
            var lineCount = text.Split('\n').Length;
            if (lineCount > 50 && (double)text.Length / lineCount < 20.0)
                return true;
        }

        return false;
    }

    public static async Task<ParsedResumeResult?> TryRefreshFromStorageAsync(
        ResumeVersion version,
        IApplicationDbContext db,
        IFileStorageService? storage,
        IResumeParserService? parser,
        CancellationToken ct)
    {
        if (storage is null || parser is null || string.IsNullOrWhiteSpace(version.StoragePath))
            return null;

        if (!LooksCorruptOrLegacy(version.ExtractedText, version.FileName, version.ExtractedSummary))
            return null;

        var stream = await storage.OpenReadAsync(version.StoragePath, ct);
        if (stream is null)
            return null;

        await using (stream)
        {
            var reparsed = await parser.ParseAsync(stream, version.FileName, version.ContentType, ct);
            if (string.IsNullOrWhiteSpace(reparsed.ExtractedText))
                return null;

            var newCorrupt = LooksCorruptOrLegacy(reparsed.ExtractedText, version.FileName, reparsed.Summary);
            if (!newCorrupt ||
                (!string.Equals(reparsed.ExtractedText, version.ExtractedText, StringComparison.Ordinal) &&
                 BadCharRatio(reparsed.ExtractedText) < BadCharRatio(version.ExtractedText)) ||
                (!string.Equals(reparsed.Summary, version.ExtractedSummary, StringComparison.Ordinal)))
            {
                version.ExtractedText = reparsed.ExtractedText;
                if (reparsed.ExtractedSkills.Count > 0)
                    version.ExtractedSkills = reparsed.ExtractedSkills;
                if (reparsed.Summary is not null)
                    version.ExtractedSummary = reparsed.Summary;
                version.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }

            return reparsed;
        }
    }

    public static string SanitizePlainText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var sb = new System.Text.StringBuilder(normalized.Length);
        foreach (var ch in normalized)
        {
            if (ch == '\n' || ch == '\t' || (ch >= 32 && ch <= 126) || IsAllowedTypographyChar(ch))
                sb.Append(ch);
            else if (ch == '\u00A0')
                sb.Append(' ');
        }
        return sb.ToString();
    }

    public static double BadCharRatio(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 1.0;
        var bad = 0;
        foreach (var ch in text)
        {
            if (ch == '\r' || ch == '\n' || ch == '\t' || ch == '\u00A0') continue;
            if (ch < 32 || (ch >= 127 && ch <= 159) || ch == '\uFFFD' || (ch > 126 && !IsAllowedTypographyChar(ch)))
                bad++;
        }
        return (double)bad / text.Length;
    }

    private static bool IsAllowedTypographyChar(char ch) =>
        ch is '•' or '·' or '–' or '—' or '’' or '‘' or '“' or '”' or '…' or '▪' or '●' or '◦' or '©' or '®' or '™' or '°';
}
