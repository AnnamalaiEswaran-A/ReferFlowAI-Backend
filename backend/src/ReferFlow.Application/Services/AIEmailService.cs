using System.Text;
using Microsoft.EntityFrameworkCore;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Domain.Entities;
using ReferFlow.Domain.Enums;
using ReferFlow.Domain.Exceptions;

namespace ReferFlow.Application.Services;

public interface IAIEmailService
{
    Task<GenerateEmailResponse> GenerateEmailAsync(Guid userId, GenerateEmailRequest request, CancellationToken ct = default);
    Task<GenerateEmailResponse> GenerateReplyAsync(Guid userId, GenerateReplyRequest request, CancellationToken ct = default);
    Task<AnalyzeJobResponse> AnalyzeJobAsync(Guid userId, AnalyzeJobRequest request, CancellationToken ct = default);
    Task SaveDraftAsync(Guid userId, SaveAiDraftRequest request, CancellationToken ct = default);
    Task<AiConfigDto> GetAiConfigAsync(Guid userId, CancellationToken ct = default);
    Task<AiConfigDto> UpdateAiConfigAsync(Guid userId, UpdateAiConfigRequest request, CancellationToken ct = default);
    Task<AiClientOptions?> ResolveUserAiOptionsAsync(Guid userId, CancellationToken ct = default);
    Task<TailorResumeResponse> TailorResumeForJobAsync(Guid userId, TailorResumeRequest request, CancellationToken ct = default);
}

public class AIEmailService : IAIEmailService
{
    private readonly IApplicationDbContext _db;
    private readonly IAiProviderClient _ai;
    private readonly ITokenEncryptionService _encryption;
    private readonly IFileStorageService? _storage;
    private readonly IResumeParserService? _parser;

    public AIEmailService(
        IApplicationDbContext db,
        IAiProviderClient ai,
        ITokenEncryptionService encryption,
        IFileStorageService? storage = null,
        IResumeParserService? parser = null)
    {
        _db = db;
        _ai = ai;
        _encryption = encryption;
        _storage = storage;
        _parser = parser;
    }

    public async Task<GenerateEmailResponse> GenerateEmailAsync(Guid userId, GenerateEmailRequest request, CancellationToken ct = default)
    {
        var profile = await _db.UserProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId, ct);

        Job? job = null;
        if (request.ApplicationId.HasValue)
        {
            var app = await _db.Applications.AsNoTracking().Include(a => a.Job)
                .FirstOrDefaultAsync(a => a.Id == request.ApplicationId.Value && a.UserId == userId && !a.IsDeleted, ct)
                ?? throw new NotFoundException("Application", request.ApplicationId.Value);
            job = app.Job;
        }
        else if (request.JobId.HasValue)
        {
            job = await _db.Jobs.AsNoTracking()
                .FirstOrDefaultAsync(j => j.Id == request.JobId.Value && j.UserId == userId && !j.IsDeleted, ct)
                ?? throw new NotFoundException("Job", request.JobId.Value);
        }

        Contact? contact = null;
        if (request.ContactId.HasValue)
        {
            contact = await _db.Contacts.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == request.ContactId.Value && c.UserId == userId && !c.IsDeleted, ct)
                ?? throw new NotFoundException("Contact", request.ContactId.Value);
        }

        ResumeVersion? resumeVersion = null;
        if (request.ResumeVersionId.HasValue)
        {
            resumeVersion = await _db.ResumeVersions
                .FirstOrDefaultAsync(r => r.Id == request.ResumeVersionId.Value && r.UserId == userId, ct);
        }
        else
        {
            var defaultResume = await _db.Resumes.Include(r => r.Versions)
                .Where(r => r.UserId == userId && !r.IsDeleted)
                .OrderByDescending(r => r.IsDefault)
                .FirstOrDefaultAsync(ct);
            resumeVersion = defaultResume?.Versions.OrderByDescending(v => v.VersionNumber).FirstOrDefault();
        }

        if (resumeVersion is not null)
            await ResumeTextHealth.TryRefreshFromStorageAsync(resumeVersion, _db, _storage, _parser, ct);

        List<EmailMessage> history = new();
        if (request.ApplicationId.HasValue && request.ContactId.HasValue)
        {
            history = await _db.EmailMessages.AsNoTracking()
                .Include(m => m.EmailThread)
                .Where(m => m.UserId == userId && m.EmailThread.ApplicationId == request.ApplicationId && m.EmailThread.ContactId == request.ContactId)
                .OrderByDescending(m => m.SentAt)
                .Take(4)
                .ToListAsync(ct);
        }

        var highlightedSkills = ComputeMatchingSkills(profile, resumeVersion, job);

        var systemPrompt = BuildSystemPrompt(request.EmailType, request.Tone, request.SectionToRegenerate);
        var userPrompt = BuildUserPrompt(profile, resumeVersion, job, contact, history, request, highlightedSkills);
        var aiOptions = await ResolveUserAiOptionsAsync(userId, ct);

        var aiResult = await _ai.GenerateCompletionAsync(systemPrompt, userPrompt, aiOptions, ct);
        var usedFallback = aiResult.ModelUsed.StartsWith("template-fallback", StringComparison.OrdinalIgnoreCase);

        if (usedFallback)
        {
            var fallback = BuildDeterministicEmail(profile, resumeVersion, job, contact, request, highlightedSkills);
            aiResult = fallback;
        }

        var generation = new AIEmailGeneration
        {
            UserId = userId,
            ApplicationId = request.ApplicationId,
            ContactId = request.ContactId,
            ResumeVersionId = resumeVersion?.Id,
            EmailType = request.EmailType,
            Tone = request.Tone,
            PromptSummary = $"{request.EmailType} ({request.Tone}) for {job?.Title ?? "General"} at {job?.CompanyName ?? contact?.CompanyName ?? "Target Company"}",
            GeneratedSubject = aiResult.Subject,
            GeneratedBody = aiResult.Body,
            ModelUsed = aiResult.ModelUsed
        };
        _db.AIEmailGenerations.Add(generation);
        await _db.SaveChangesAsync(ct);

        return new GenerateEmailResponse(generation.Id, aiResult.Subject, aiResult.Body, aiResult.ModelUsed, highlightedSkills, usedFallback);
    }

    public async Task<TailorResumeResponse> TailorResumeForJobAsync(Guid userId, TailorResumeRequest request, CancellationToken ct = default)
    {
        var profile = await _db.UserProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId, ct);

        Job? job = null;
        if (request.ApplicationId.HasValue)
        {
            var app = await _db.Applications.AsNoTracking().Include(a => a.Job)
                .FirstOrDefaultAsync(a => a.Id == request.ApplicationId.Value && a.UserId == userId && !a.IsDeleted, ct)
                ?? throw new NotFoundException("Application", request.ApplicationId.Value);
            job = app.Job;
        }
        else if (request.JobId.HasValue)
        {
            job = await _db.Jobs.AsNoTracking()
                .FirstOrDefaultAsync(j => j.Id == request.JobId.Value && j.UserId == userId && !j.IsDeleted, ct)
                ?? throw new NotFoundException("Job", request.JobId.Value);
        }

        ResumeVersion? resumeVersion = null;
        if (request.ResumeVersionId.HasValue)
        {
            resumeVersion = await _db.ResumeVersions
                .FirstOrDefaultAsync(r => r.Id == request.ResumeVersionId.Value && r.UserId == userId, ct);
        }
        if (resumeVersion is null)
        {
            var defaultResume = await _db.Resumes.Include(r => r.Versions)
                .Where(r => r.UserId == userId && !r.IsDeleted)
                .OrderByDescending(r => r.IsDefault)
                .FirstOrDefaultAsync(ct);
            resumeVersion = defaultResume?.Versions.OrderByDescending(v => v.VersionNumber).FirstOrDefault()
                ?? throw new DomainException("Upload a resume first before tailoring it to a job description.", "NO_RESUME_FOUND");
        }

        // Self-heal legacy or binary-corrupt PDF/DOCX ExtractedText directly from the original stored file
        await ResumeTextHealth.TryRefreshFromStorageAsync(resumeVersion, _db, _storage, _parser, ct);

        var jobTitle = job?.Title ?? "Target Role";
        var companyName = job?.CompanyName ?? "Target Company";
        var jdText = !string.IsNullOrWhiteSpace(request.JobDescriptionOverride)
            ? request.JobDescriptionOverride
            : (job?.Description ?? string.Empty);

        var rawOriginalText = resumeVersion.ExtractedText ?? string.Empty;
        var originalText = ResumeTextHealth.LooksCorruptOrLegacy(rawOriginalText, resumeVersion.FileName) && ResumeTextHealth.BadCharRatio(rawOriginalText) > 0.15
            ? BuildCleanProfileFallbackText(profile, resumeVersion)
            : ResumeTextHealth.SanitizePlainText(rawOriginalText);
        var originalSummary = resumeVersion.ExtractedSummary ?? string.Empty;
        var originalSkills = resumeVersion.ExtractedSkills.ToList();
        var highlightedSkills = ComputeMatchingSkills(profile, resumeVersion, job);
        if (highlightedSkills.Count == 0 && originalSkills.Count > 0)
            highlightedSkills = originalSkills.Take(5).ToList();

        var aiOptions = await ResolveUserAiOptionsAsync(userId, ct);
        string? tailoredSummary = null;
        string? tailoredText = null;
        var changes = new List<string>();
        var modelUsed = "deterministic-jd-tailor-v1";

        if (aiOptions is not null && !string.IsNullOrWhiteSpace(originalText))
        {
            var sysPrompt = """
                You are an expert ATS resume editor for ReferFlow.
                Task: Create a JD-tailored temporary version of the candidate's resume without altering any facts.
                Rules:
                1. NEVER fabricate employers, degrees, dates, titles, metrics, or skills not present in the original resume/profile.
                2. Rewrite the professional summary and headline/emphasis slightly so they highlight experience relevant to the target Job Description.
                3. Reorder or emphasize matching verified technical skills naturally.
                4. Keep the full resume readable, preserving original contact info, work history, dates, and education.
                5. Output strictly in these sections:
                TAILORED_SUMMARY:
                <2-3 sentence tailored summary>
                CHANGES:
                - <change 1>
                - <change 2>
                TAILORED_RESUME:
                <full tailored plain-text resume preserving clear lines>
                """;

            var userPrompt = new StringBuilder();
            userPrompt.AppendLine($"Target Role: {jobTitle} at {companyName}");
            if (highlightedSkills.Count > 0)
                userPrompt.AppendLine($"Verified Overlapping Skills: {string.Join(", ", highlightedSkills)}");
            userPrompt.AppendLine($"Job Description:\n{(jdText.Length > 2000 ? jdText[..2000] : jdText)}");
            userPrompt.AppendLine($"Original Resume ({resumeVersion.FileName}):\n{(originalText.Length > 4500 ? originalText[..4500] : originalText)}");

            var aiRes = await _ai.GenerateCompletionAsync(sysPrompt, userPrompt.ToString(), aiOptions, ct);
            if (!aiRes.ModelUsed.StartsWith("template-fallback", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(aiRes.Body))
            {
                modelUsed = aiRes.ModelUsed;
                ParseTailoredAiOutput(aiRes.Body, out tailoredSummary, out changes, out tailoredText);
            }
        }

        // Deterministic JD tailoring fallback (when no AI key configured or AI output omitted sections)
        if (string.IsNullOrWhiteSpace(tailoredSummary))
        {
            var expText = profile is not null && profile.TotalExperienceYears > 0
                ? $"{profile.TotalExperienceYears:0.#}+ years of experience"
                : "hands-on engineering experience";
            var rolePhrase = !string.IsNullOrWhiteSpace(profile?.CurrentDesignation)
                ? profile.CurrentDesignation
                : jobTitle;
            var skillsPhrase = highlightedSkills.Count > 0
                ? string.Join(", ", highlightedSkills)
                : string.Join(", ", originalSkills.Take(5));

            tailoredSummary = $"{rolePhrase} targeting {jobTitle} at {companyName}, bringing {expText}" +
                              (!string.IsNullOrWhiteSpace(skillsPhrase) ? $" with focus on {skillsPhrase}." : ".");
        }

        if (changes.Count == 0)
        {
            changes.Add($"Tailored professional summary toward {jobTitle} at {companyName}");
            if (highlightedSkills.Count > 0)
                changes.Add($"Emphasized JD-matching verified skills: {string.Join(", ", highlightedSkills)}");
            changes.Add("Preserved all factual employment history, dates, and education from original resume");
        }

        if (string.IsNullOrWhiteSpace(tailoredText))
        {
            tailoredText = BuildDeterministicTailoredResumeText(originalText, originalSummary, tailoredSummary, jobTitle, companyName, highlightedSkills, originalSkills, profile);
        }

        return new TailorResumeResponse(
            resumeVersion.Id,
            resumeVersion.FileName,
            jobTitle,
            companyName,
            originalSummary,
            tailoredSummary,
            originalText,
            tailoredText,
            originalSkills,
            highlightedSkills,
            changes,
            modelUsed);
    }

    private static void ParseTailoredAiOutput(string raw, out string? summary, out List<string> changes, out string? fullText)
    {
        summary = null;
        changes = new List<string>();
        fullText = null;

        var sumIdx = raw.IndexOf("TAILORED_SUMMARY:", StringComparison.OrdinalIgnoreCase);
        var chgIdx = raw.IndexOf("CHANGES:", StringComparison.OrdinalIgnoreCase);
        var resIdx = raw.IndexOf("TAILORED_RESUME:", StringComparison.OrdinalIgnoreCase);

        if (sumIdx >= 0)
        {
            var start = sumIdx + "TAILORED_SUMMARY:".Length;
            var end = chgIdx > start ? chgIdx : (resIdx > start ? resIdx : raw.Length);
            summary = raw[start..end].Trim();
        }

        if (chgIdx >= 0)
        {
            var start = chgIdx + "CHANGES:".Length;
            var end = resIdx > start ? resIdx : raw.Length;
            changes = raw[start..end]
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(l => l.TrimStart('-', '*', '•', ' '))
                .Where(l => l.Length > 2)
                .Take(6)
                .ToList();
        }

        if (resIdx >= 0)
        {
            fullText = raw[(resIdx + "TAILORED_RESUME:".Length)..].Trim();
        }
    }

    private static readonly HashSet<string> SummaryHeadings = new(StringComparer.OrdinalIgnoreCase)
    {
        "PROFESSIONAL SUMMARY", "SUMMARY", "EXECUTIVE SUMMARY", "CAREER SUMMARY", "PROFILE", "OBJECTIVE", "ABOUT ME"
    };

    private static readonly HashSet<string> SkillsHeadings = new(StringComparer.OrdinalIgnoreCase)
    {
        "KEY SKILLS", "SKILLS", "TECHNICAL SKILLS", "CORE COMPETENCIES", "COMPETENCIES", "TECH STACK", "TOOLS & TECHNOLOGIES"
    };

    private static readonly HashSet<string> KnownSectionHeadings = new(StringComparer.OrdinalIgnoreCase)
    {
        "PROFESSIONAL SUMMARY", "SUMMARY", "EXECUTIVE SUMMARY", "CAREER SUMMARY", "PROFILE", "OBJECTIVE", "ABOUT ME",
        "KEY SKILLS", "SKILLS", "TECHNICAL SKILLS", "CORE COMPETENCIES", "COMPETENCIES", "TECH STACK", "TOOLS & TECHNOLOGIES",
        "EXPERIENCE", "WORK EXPERIENCE", "PROFESSIONAL EXPERIENCE", "EMPLOYMENT HISTORY", "CAREER HISTORY",
        "PROJECTS", "KEY PROJECTS", "EDUCATION", "ACADEMIC BACKGROUND", "CERTIFICATIONS", "ACHIEVEMENTS", "AWARDS",
        "PUBLICATIONS", "LANGUAGES", "LEADERSHIP", "VOLUNTEER"
    };

    private static string NormalizeHeadingKey(string line) => line.Trim().TrimEnd(':').Trim();

    private static bool IsKnownOrCapsSectionHeading(string line)
    {
        var t = NormalizeHeadingKey(line);
        if (t.Length < 3 || t.Length > 45) return false;
        if (KnownSectionHeadings.Contains(t)) return true;
        return t == t.ToUpperInvariant() && t.Any(char.IsLetter) && !t.StartsWith('-') && !t.StartsWith('•');
    }

    private static string BuildCleanProfileFallbackText(UserProfile? profile, ResumeVersion version)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(profile?.FullName)) sb.AppendLine(profile.FullName);
        if (!string.IsNullOrWhiteSpace(profile?.CurrentDesignation)) sb.AppendLine(profile.CurrentDesignation);
        if (!string.IsNullOrWhiteSpace(profile?.ContactEmail)) sb.AppendLine(profile.ContactEmail);
        if (!string.IsNullOrWhiteSpace(version.ExtractedSummary))
        {
            sb.AppendLine();
            sb.AppendLine("PROFESSIONAL SUMMARY");
            sb.AppendLine(ResumeTextHealth.SanitizePlainText(version.ExtractedSummary));
        }
        return sb.ToString().Trim();
    }

    private static string BuildDeterministicTailoredResumeText(
        string originalText,
        string originalSummary,
        string tailoredSummary,
        string jobTitle,
        string companyName,
        List<string> highlightedSkills,
        List<string> originalSkills,
        UserProfile? profile)
    {
        var sb = new StringBuilder();
        var lines = (originalText ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n')
            .Split('\n')
            .Select(l => l.TrimEnd())
            .ToList();

        // Keep top contact/header block intact before the first blank line or section heading
        var headerCount = 0;
        foreach (var line in lines)
        {
            if (headerCount >= 5) break;
            if (string.IsNullOrWhiteSpace(line) && headerCount > 0) break;
            if (IsKnownOrCapsSectionHeading(line)) break;
            if (line.Length > 110) break;
            if (!string.IsNullOrWhiteSpace(line))
                sb.AppendLine(line);
            headerCount++;
        }

        sb.AppendLine($"Target Role: {jobTitle} -- {companyName}");
        sb.AppendLine();
        sb.AppendLine("PROFESSIONAL SUMMARY");
        sb.AppendLine(tailoredSummary);
        sb.AppendLine();

        var orderedSkills = highlightedSkills
            .Concat(originalSkills.Where(s => !highlightedSkills.Contains(s, StringComparer.OrdinalIgnoreCase)))
            .Concat(profile?.TechnicalSkills.Where(s => !highlightedSkills.Contains(s, StringComparer.OrdinalIgnoreCase) && !originalSkills.Contains(s, StringComparer.OrdinalIgnoreCase)) ?? Array.Empty<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(24)
            .ToList();

        if (orderedSkills.Count > 0)
        {
            sb.AppendLine("KEY SKILLS");
            sb.AppendLine(string.Join(" | ", orderedSkills));
            sb.AppendLine();
        }

        // Preserve remaining sections (Experience, Projects, Education, etc.) while replacing old Summary/Skills in-place
        var skipSection = false;
        var prevBlank = true;
        foreach (var line in lines.Skip(headerCount))
        {
            var trimmed = line.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                if (!skipSection && !prevBlank)
                {
                    sb.AppendLine();
                    prevBlank = true;
                }
                continue;
            }

            var key = NormalizeHeadingKey(trimmed);
            if (SummaryHeadings.Contains(key) || SkillsHeadings.Contains(key))
            {
                skipSection = true;
                continue;
            }

            if (IsKnownOrCapsSectionHeading(trimmed))
            {
                skipSection = false;
                if (!prevBlank) sb.AppendLine();
            }

            if (skipSection) continue;

            sb.AppendLine(trimmed);
            prevBlank = false;
        }

        return sb.ToString().Trim();
    }

    public async Task<GenerateEmailResponse> GenerateReplyAsync(Guid userId, GenerateReplyRequest request, CancellationToken ct = default)
    {
        var thread = await _db.EmailThreads.AsNoTracking()
            .Include(t => t.Job)
            .Include(t => t.Contact)
            .Include(t => t.Messages)
            .FirstOrDefaultAsync(t => t.Id == request.EmailThreadId && t.UserId == userId, ct)
            ?? throw new NotFoundException("EmailThread", request.EmailThreadId);

        var profile = await _db.UserProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId, ct);
        var lastMessages = thread.Messages.OrderByDescending(m => m.SentAt).Take(5).Reverse().ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"Sender Profile: {profile?.FullName ?? "Candidate"}, {profile?.CurrentDesignation ?? ""} ({profile?.TotalExperienceYears ?? 0} yrs exp)");
        sb.AppendLine($"Recipient: {thread.Contact?.Name ?? lastMessages.LastOrDefault()?.FromName ?? "Contact"} ({thread.Contact?.Designation ?? "Team Member"})");
        if (thread.Job is not null)
            sb.AppendLine($"Role: {thread.Job.Title} at {thread.Job.CompanyName} (ID: {thread.Job.ExternalJobId ?? "N/A"})");
        sb.AppendLine("Recent Conversation:");
        foreach (var m in lastMessages)
            sb.AppendLine($"[{m.Direction} {m.SentAt:u}] {m.FromName ?? m.FromEmail}: {m.BodyText}");
        if (!string.IsNullOrWhiteSpace(request.CustomInstructions))
            sb.AppendLine($"User Instructions: {request.CustomInstructions}");

        var systemPrompt = $"Write a concise, polite, {request.Tone} email reply. Never invent qualifications or experience not present in the sender profile.";
        var aiOptions = await ResolveUserAiOptionsAsync(userId, ct);
        var result = await _ai.GenerateCompletionAsync(systemPrompt, sb.ToString(), aiOptions, ct);

        if (result.ModelUsed.StartsWith("template-fallback", StringComparison.OrdinalIgnoreCase))
        {
            var contactFirstName = (thread.Contact?.Name ?? "there").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "there";
            var senderName = profile?.FullName ?? "Best regards";
            var rolePhrase = thread.Job is not null ? $"the {thread.Job.Title} role at {thread.Job.CompanyName}" : "this opportunity";
            var subject = thread.Subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) ? thread.Subject : $"Re: {thread.Subject}";
            var body = $"Hi {contactFirstName},\n\nThank you so much for getting back to me regarding {rolePhrase}! I really appreciate your time and help.\n\nPlease let me know if there is any additional information or resume version I can share to make things easy on your end.\n\nBest regards,\n{senderName}";
            result = new AiCompletionResult(subject, body, result.ModelUsed);
        }

        var generation = new AIEmailGeneration
        {
            UserId = userId,
            ApplicationId = thread.ApplicationId,
            ContactId = thread.ContactId,
            EmailType = EmailType.FollowUp,
            Tone = request.Tone,
            PromptSummary = $"Reply to thread: {thread.Subject}",
            GeneratedSubject = result.Subject,
            GeneratedBody = result.Body,
            ModelUsed = result.ModelUsed
        };
        _db.AIEmailGenerations.Add(generation);
        await _db.SaveChangesAsync(ct);

        return new GenerateEmailResponse(generation.Id, result.Subject, result.Body, result.ModelUsed, new(), result.ModelUsed.StartsWith("template-fallback"));
    }

    public async Task<AnalyzeJobResponse> AnalyzeJobAsync(Guid userId, AnalyzeJobRequest request, CancellationToken ct = default)
    {
        var profile = await _db.UserProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId, ct);
        Job? job = request.JobId.HasValue
            ? await _db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == request.JobId.Value && j.UserId == userId && !j.IsDeleted, ct)
            : null;

        var description = request.JobDescription ?? job?.Description ?? string.Empty;
        var resumeVersion = request.ResumeVersionId.HasValue
            ? await _db.ResumeVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == request.ResumeVersionId.Value && v.UserId == userId, ct)
            : await _db.ResumeVersions.AsNoTracking().Where(v => v.UserId == userId && v.IsActive).FirstOrDefaultAsync(ct);

        var candidateSkills = (profile?.TechnicalSkills ?? new List<string>())
            .Concat(resumeVersion?.ExtractedSkills ?? new List<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var jobSkills = (job?.RequiredSkills.Any() == true ? job.RequiredSkills : ExtractSkillsFromText(description))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var matching = jobSkills.Where(s => candidateSkills.Contains(s)).ToList();
        var missing = jobSkills.Where(s => !candidateSkills.Contains(s)).ToList();
        var score = jobSkills.Count == 0 ? 75 : (int)Math.Round((double)matching.Count / jobSkills.Count * 100);

        var angles = new List<string>
        {
            matching.Count > 0 ? $"Lead with verified experience in {string.Join(", ", matching.Take(3))}." : "Lead with your current role impact and transferable engineering delivery.",
            job?.ExternalJobId is not null ? $"Reference Job ID {job.ExternalJobId} directly so the referrer can locate the requisition quickly." : "Include a concise summary of why this team aligns with your background.",
            "Keep the ask clear and low-friction (offer to share resume + tailored blurb)."
        };

        var summary = jobSkills.Count > 0
            ? $"Matched {matching.Count} of {jobSkills.Count} identified skills ({score}% overlap)."
            : "Analyzed job description; add specific required skills to refine match scoring.";

        return new AnalyzeJobResponse(jobSkills, matching, missing, score, summary, angles);
    }

    public async Task SaveDraftAsync(Guid userId, SaveAiDraftRequest request, CancellationToken ct = default)
    {
        var gen = await _db.AIEmailGenerations.FirstOrDefaultAsync(g => g.Id == request.GenerationId && g.UserId == userId, ct)
            ?? throw new NotFoundException("AIEmailGeneration", request.GenerationId);

        gen.GeneratedSubject = request.Subject;
        gen.GeneratedBody = request.Body;
        gen.IsDraftSaved = true;
        gen.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    public async Task<AiConfigDto> GetAiConfigAsync(Guid userId, CancellationToken ct = default)
    {
        var cfg = await _db.UserAiConfigs.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == userId, ct);
        if (cfg is null)
            return new AiConfigDto("Gemini", "gemini-2.0-flash", null, false, true);

        return new AiConfigDto(cfg.Provider, cfg.Model, cfg.BaseUrl, !string.IsNullOrWhiteSpace(cfg.EncryptedApiKey), cfg.EnableWebJobSearch);
    }

    public async Task<AiConfigDto> UpdateAiConfigAsync(Guid userId, UpdateAiConfigRequest request, CancellationToken ct = default)
    {
        var cfg = await _db.UserAiConfigs.FirstOrDefaultAsync(x => x.UserId == userId, ct);
        if (cfg is null)
        {
            cfg = new UserAiConfig { UserId = userId };
            _db.UserAiConfigs.Add(cfg);
        }

        cfg.Provider = string.IsNullOrWhiteSpace(request.Provider) ? "Gemini" : request.Provider.Trim();
        cfg.Model = string.IsNullOrWhiteSpace(request.Model) ? "gemini-2.0-flash" : request.Model.Trim();
        cfg.BaseUrl = string.IsNullOrWhiteSpace(request.BaseUrl) ? null : request.BaseUrl.Trim();
        cfg.EnableWebJobSearch = request.EnableWebJobSearch;
        if (!string.IsNullOrWhiteSpace(request.ApiKey))
            cfg.EncryptedApiKey = _encryption.Encrypt(request.ApiKey.Trim());
        cfg.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(ct);
        return new AiConfigDto(cfg.Provider, cfg.Model, cfg.BaseUrl, !string.IsNullOrWhiteSpace(cfg.EncryptedApiKey), cfg.EnableWebJobSearch);
    }

    public async Task<AiClientOptions?> ResolveUserAiOptionsAsync(Guid userId, CancellationToken ct = default)
    {
        var cfg = await _db.UserAiConfigs.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == userId, ct);
        if (cfg is null || string.IsNullOrWhiteSpace(cfg.EncryptedApiKey))
            return null;

        try
        {
            var key = _encryption.Decrypt(cfg.EncryptedApiKey);
            if (string.IsNullOrWhiteSpace(key)) return null;
            return new AiClientOptions(cfg.Provider, key, cfg.Model, cfg.BaseUrl, cfg.EnableWebJobSearch);
        }
        catch
        {
            return null;
        }
    }

    private static List<string> ComputeMatchingSkills(UserProfile? profile, ResumeVersion? resume, Job? job)
    {
        var userSkills = (profile?.TechnicalSkills ?? new List<string>())
            .Concat(resume?.ExtractedSkills ?? new List<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (job?.RequiredSkills.Any() == true)
        {
            var overlap = userSkills.Where(u => job.RequiredSkills.Contains(u, StringComparer.OrdinalIgnoreCase)).ToList();
            if (overlap.Count > 0) return overlap.Take(5).ToList();
        }

        return userSkills.Take(5).ToList();
    }

    private static string BuildSystemPrompt(EmailType emailType, EmailTone tone, string? section)
    {
        var sectionInstruction = string.IsNullOrWhiteSpace(section)
            ? "Generate both a crisp Subject line and full email Body."
            : $"Regenerate primarily the '{section}' section while preserving factual consistency with the existing draft.";

        return $"""
            You are an expert career outreach writing assistant for ReferFlow.
            Task: Write a {tone} {emailType} email.
            Rules:
            1. NEVER invent, exaggerate, or fabricate skills, companies, degrees, metrics, or years of experience not explicitly present in the provided User Profile or Resume.
            2. Avoid generic lengthy introductions; get to the point respectfully in the first two sentences.
            3. Highlight only verified skills/experience relevant to the target job.
            4. {sectionInstruction}
            5. Output format:
            SUBJECT: <subject line>
            BODY:
            <email body>
            """;
    }

    private static string BuildUserPrompt(
        UserProfile? profile,
        ResumeVersion? resume,
        Job? job,
        Contact? contact,
        List<EmailMessage> history,
        GenerateEmailRequest req,
        List<string> highlightedSkills)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== CANDIDATE PROFILE (FACTUAL SOURCE OF TRUTH) ===");
        if (profile is not null)
        {
            sb.AppendLine($"Name: {profile.FullName}");
            sb.AppendLine($"Headline: {profile.Headline}");
            sb.AppendLine($"Current Role: {profile.CurrentDesignation} at {profile.CurrentCompany} ({profile.TotalExperienceYears} years experience)");
            sb.AppendLine($"Verified Skills: {string.Join(", ", profile.TechnicalSkills)}");
        }
        if (resume is not null && !string.IsNullOrWhiteSpace(resume.ExtractedText) &&
            !ResumeTextHealth.LooksCorruptOrLegacy(resume.ExtractedText, resume.FileName))
        {
            var cleanText = ResumeTextHealth.SanitizePlainText(resume.ExtractedText);
            var snippet = cleanText.Length > 1800 ? cleanText[..1800] : cleanText;
            sb.AppendLine($"Resume Highlights:\n{snippet}");
        }

        sb.AppendLine("=== TARGET OPPORTUNITY ===");
        if (job is not null)
        {
            sb.AppendLine($"Company: {job.CompanyName}");
            sb.AppendLine($"Title: {job.Title}");
            sb.AppendLine($"Job ID: {job.ExternalJobId ?? "N/A"}");
            sb.AppendLine($"Location: {job.Location ?? "N/A"}");
            sb.AppendLine($"Required Skills: {string.Join(", ", job.RequiredSkills)}");
            var descSnippet = job.Description.Length > 1200 ? job.Description[..1200] : job.Description;
            sb.AppendLine($"Description:\n{descSnippet}");
        }

        sb.AppendLine("=== RECIPIENT ===");
        if (contact is not null)
        {
            sb.AppendLine($"Name: {contact.Name}");
            sb.AppendLine($"Designation: {contact.Designation ?? "Team Member"}");
            sb.AppendLine($"Relationship: {contact.RelationshipType}");
            sb.AppendLine($"Company: {contact.CompanyName}");
        }

        if (highlightedSkills.Count > 0)
            sb.AppendLine($"Skills to emphasize: {string.Join(", ", highlightedSkills)}");

        if (history.Count > 0)
        {
            sb.AppendLine("=== PREVIOUS CONVERSATION ===");
            foreach (var m in history)
                sb.AppendLine($"[{m.Direction}] {m.Subject}: {m.BodyText}");
        }

        if (!string.IsNullOrWhiteSpace(req.ExistingBody))
            sb.AppendLine($"=== EXISTING DRAFT ===\nSubject: {req.ExistingSubject}\n{req.ExistingBody}");

        if (!string.IsNullOrWhiteSpace(req.CustomInstructions))
            sb.AppendLine($"=== ADDITIONAL USER INSTRUCTIONS ===\n{req.CustomInstructions}");

        return sb.ToString();
    }

    private static string CleanCompanyForEmail(string? rawCompany)
    {
        if (string.IsNullOrWhiteSpace(rawCompany)) return "your team";
        var cleaned = rawCompany.Split(new[] { " — ", " – ", " | " }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0];
        return string.IsNullOrWhiteSpace(cleaned) ? "your team" : cleaned.Trim();
    }

    private static string CleanPersonNameForSignature(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return "Best regards";
        var trimmed = rawName.Trim();
        if (trimmed == trimmed.ToUpperInvariant() && trimmed.Any(char.IsLetter))
            return System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(trimmed.ToLowerInvariant());
        return trimmed;
    }

    private static string? CleanRecipientTitle(string? rawDesignation)
    {
        if (string.IsNullOrWhiteSpace(rawDesignation)) return null;
        var part = rawDesignation.Split(new[] { ';', '|', '·', '—', '–' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(p =>
                p.Length is >= 3 and <= 45 &&
                !p.StartsWith("Experience", StringComparison.OrdinalIgnoreCase) &&
                !p.Contains("...", StringComparison.Ordinal) &&
                !p.Contains(", India", StringComparison.OrdinalIgnoreCase) &&
                !p.Contains("Bengaluru", StringComparison.OrdinalIgnoreCase) &&
                !p.Contains("Chennai", StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(part)) return null;
        var atIdx = part.IndexOf(" at ", StringComparison.OrdinalIgnoreCase);
        if (atIdx > 3) part = part[..atIdx].Trim();
        return part.Length is >= 3 and <= 42 ? part : null;
    }

    private static string FormatPublicJobIdSuffix(string? externalJobId)
    {
        if (string.IsNullOrWhiteSpace(externalJobId)) return string.Empty;
        var id = externalJobId.Trim();
        if (id.StartsWith("cap-", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("jobicy-", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("remotive-", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("himalayas-", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("remoteok-", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("arbeitnow-", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("web-", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("manual-", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }
        return $" (Job ID: {id})";
    }

    private static string? ExtractCleanSummarySnippet(ResumeVersion? resume)
    {
        var summary = resume?.ExtractedSummary?.Trim();
        if (!string.IsNullOrWhiteSpace(summary) &&
            !summary.Contains('|') &&
            !summary.Contains('@') &&
            !summary.Contains("Identity", StringComparison.Ordinal) &&
            !summary.Contains("PROFESSIONAL SUMMARY", StringComparison.OrdinalIgnoreCase) &&
            !summary.StartsWith("Uploaded resume (", StringComparison.OrdinalIgnoreCase))
        {
            // Skip mid-word truncated fragments like "... enterprise w..."
            var clean = summary.EndsWith("...") && summary.Length > 240 ? null : summary;
            if (!string.IsNullOrWhiteSpace(clean))
                return clean;
        }

        if (string.IsNullOrWhiteSpace(resume?.ExtractedText) ||
            ResumeTextHealth.LooksCorruptOrLegacy(resume.ExtractedText, resume.FileName))
        {
            return null;
        }

        var lines = resume.ExtractedText.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var inSummary = false;
        var collected = new List<string>();
        foreach (var line in lines)
        {
            var key = line.TrimEnd(':').Trim();
            if (SummaryHeadings.Contains(key))
            {
                inSummary = true;
                continue;
            }
            if (!inSummary) continue;
            if (IsKnownOrCapsSectionHeading(line)) break;
            if (line.Length >= 25 && !line.Contains('@') && !line.Contains('|'))
            {
                collected.Add(line.TrimStart('•', '-', '*').Trim());
                if (collected.Sum(x => x.Length) >= 220) break;
            }
        }

        if (collected.Count == 0) return null;
        var joined = string.Join(" ", collected);
        var sentMatches = System.Text.RegularExpressions.Regex.Matches(joined, @"\.(?=\s|$)");
        var sentenceEnd = sentMatches.Cast<System.Text.RegularExpressions.Match>()
            .Select(m => m.Index)
            .FirstOrDefault(idx => idx is >= 40 and <= 240);
        return sentenceEnd > 0 ? joined[..(sentenceEnd + 1)] : (joined.Length <= 240 ? joined : null);
    }

    private static AiCompletionResult BuildDeterministicEmail(
        UserProfile? profile,
        ResumeVersion? resume,
        Job? job,
        Contact? contact,
        GenerateEmailRequest req,
        List<string> highlightedSkills)
    {
        var recipientFirst = (contact?.Name ?? "there").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "there";
        var senderName = CleanPersonNameForSignature(profile?.FullName);
        var roleTitle = string.IsNullOrWhiteSpace(job?.Title) ? "Software Engineer" : job.Title.Trim();
        var company = CleanCompanyForEmail(job?.CompanyName ?? contact?.CompanyName);
        var jobIdPart = FormatPublicJobIdSuffix(job?.ExternalJobId);

        var designation = string.IsNullOrWhiteSpace(profile?.CurrentDesignation)
            ? "Software Engineer"
            : profile.CurrentDesignation.Trim();
        var currentCompany = string.IsNullOrWhiteSpace(profile?.CurrentCompany)
            ? null
            : profile.CurrentCompany.Split(',')[0].Trim();

        var expSentence = profile is not null && profile.TotalExperienceYears > 0
            ? $"I am a {designation}" +
              (!string.IsNullOrWhiteSpace(currentCompany) ? $" at {currentCompany}" : "") +
              $" with {profile.TotalExperienceYears:0.#}+ years of hands-on experience"
            : $"I am a {designation}" + (!string.IsNullOrWhiteSpace(currentCompany) ? $" at {currentCompany}" : "") + " with hands-on experience";

        var skillsPart = highlightedSkills.Count > 0
            ? string.Join(", ", highlightedSkills.Take(5))
            : "software engineering and backend delivery";

        var cleanRole = CleanRecipientTitle(contact?.Designation);
        var subject = req.EmailType switch
        {
            EmailType.FollowUp => $"Following up: {roleTitle}{jobIdPart} at {company}",
            EmailType.ThankYou => $"Thank you — {roleTitle} at {company}",
            EmailType.ApplicationStatusInquiry => $"Quick check-in: {roleTitle}{jobIdPart} at {company}",
            EmailType.RecruiterOutreach => $"Interest in {roleTitle}{jobIdPart} at {company} — {senderName}",
            _ => $"Referral request for {roleTitle}{jobIdPart} at {company}"
        };

        var opening = req.EmailType switch
        {
            EmailType.FollowUp => $"I hope you're doing well. I wanted to follow up briefly on the {roleTitle}{jobIdPart} opening at {company}.",
            EmailType.ThankYou => $"Thank you again for taking the time to connect regarding the {roleTitle} position at {company}.",
            EmailType.RecruiterOutreach => $"I hope you're doing well. I'm reaching out regarding the {roleTitle}{jobIdPart} opening at {company} and would love to be considered.",
            _ => req.Tone switch
            {
                EmailTone.Warm => $"I hope your week is going well! I'm reaching out to ask if you might be open to referring me for the {roleTitle}{jobIdPart} role at {company}.",
                EmailTone.Formal => $"I hope you are doing well. I am writing to express my strong interest in the {roleTitle}{jobIdPart} position at {company}.",
                _ => !string.IsNullOrWhiteSpace(cleanRole)
                    ? $"I hope you're doing well. Given your role as {cleanRole} at {company}, I wanted to reach out about the {roleTitle}{jobIdPart} opening."
                    : $"I hope you're doing well. I'm reaching out to ask if you could consider referring me for the {roleTitle}{jobIdPart} position at {company}."
            }
        };

        var proseHighlight = ExtractCleanSummarySnippet(resume);
        var backgroundParagraph = $"{expSentence} working with {skillsPart}.";
        if (!string.IsNullOrWhiteSpace(proseHighlight) &&
            !proseHighlight.Contains(designation, StringComparison.OrdinalIgnoreCase))
        {
            backgroundParagraph += $" {proseHighlight}";
        }

        var ask = req.EmailType switch
        {
            EmailType.FollowUp => $"If you have a moment to share an update or point me in the right direction, I would greatly appreciate it.",
            EmailType.ThankYou => $"I truly appreciate your support and guidance throughout the process.",
            EmailType.RecruiterOutreach => $"Given the overlap with the role requirements, I'd welcome the chance to share my resume or have a brief conversation.",
            _ => $"If you feel my background is a fit, would you be open to referring me for {roleTitle}{jobIdPart}? I've kept this brief and would be glad to share my resume."
        };

        var body =
            $"Hi {recipientFirst},\n\n" +
            $"{opening}\n\n" +
            $"{backgroundParagraph}\n\n" +
            $"{ask}\n\n" +
            $"Thank you for your time and consideration!\n\n" +
            $"Best regards,\n{senderName}" +
            (!string.IsNullOrWhiteSpace(profile?.LinkedInUrl) ? $"\n{profile.LinkedInUrl}" : "");

        return new AiCompletionResult(subject, body, "template-fallback-v1");
    }

    private static List<string> ExtractSkillsFromText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new();
        var known = new[]
        {
            "C#", ".NET", "ASP.NET Core", "React", "TypeScript", "JavaScript", "PostgreSQL",
            "SQL", "Docker", "Kubernetes", "Azure", "AWS", "GCP", "Python", "Java", "Go",
            "GraphQL", "REST", "Redis", "Kafka", "Tailwind", "Node.js", "Entity Framework"
        };
        return known.Where(k => text.Contains(k, StringComparison.OrdinalIgnoreCase)).ToList();
    }
}
