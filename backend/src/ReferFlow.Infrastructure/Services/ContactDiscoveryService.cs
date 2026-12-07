using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;

namespace ReferFlow.Infrastructure.Services;

public class ContactDiscoveryService : IContactDiscoveryService
{
    private readonly IApplicationDbContext _db;
    private readonly HttpClient _http;
    private readonly IConfiguration _config;
    private readonly ILogger<ContactDiscoveryService> _logger;
    private readonly IMailboxVerifier _verifier;

    private static readonly HashSet<string> AggregatorDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "remotive.com", "himalayas.app", "remoteok.com", "arbeitnow.com", "arbeitnow.nl",
        "jobicy.com", "linkedin.com", "indeed.com", "naukri.com", "glassdoor.com",
        "boards.greenhouse.io", "jobs.lever.co", "jobs.ashbyhq.com", "myworkdayjobs.com"
    };

    private static readonly HashSet<string> GenericEmailPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "noreply", "no-reply", "donotreply", "support", "info", "sales", "billing",
        "privacy", "security", "legal", "press", "media", "marketing", "admin",
        "webmaster", "hello", "careers", "jobs", "talent", "recruiting", "hr", "people", "office", "contact", "team"
    };

    private static readonly HashSet<string> SalesAndSupportPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "sales", "support", "customer", "customerservice", "customercare", "help",
        "hello", "contact", "info", "billing", "privacy", "legal", "security",
        "careers", "jobs", "talent", "recruiting", "hr", "team", "press", "inquiries"
    };

    private static readonly HashSet<string> ThirdPartyEmailDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com", "googlemail.com", "outlook.com", "hotmail.com", "live.com", "yahoo.com",
        "icloud.com", "proton.me", "protonmail.com", "aol.com", "zendesk.com", "intercom.io",
        "intercom-mail.com", "freshdesk.com", "helpscout.net", "salesforce.com", "hubspot.com",
        "mailchimp.com", "sendgrid.net", "sentry.io", "wixpress.com", "squarespace.com",
        "shopify.com", "example.com", "domain.com", "email.com", "test.com", "linkedin.com"
    };

    private static readonly EmailPattern[] PatternSearchOrder =
    {
        EmailPattern.FirstDotLast,
        EmailPattern.FirstDotLastInitial
    };

    public enum EmailPattern
    {
        Unknown,
        FirstDotLast,
        FirstDotLastInitial
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public ContactDiscoveryService(
        IApplicationDbContext db,
        HttpClient http,
        IConfiguration config,
        ILogger<ContactDiscoveryService> logger)
        : this(db, http, config, logger, null)
    {
    }

    public ContactDiscoveryService(
        IApplicationDbContext db,
        HttpClient http,
        IConfiguration config,
        ILogger<ContactDiscoveryService> logger,
        IMailboxVerifier? verifier)
    {
        _db = db;
        _http = http;
        _config = config;
        _http.Timeout = TimeSpan.FromSeconds(10);
        _logger = logger;
        _verifier = verifier ?? new DnsSmtpMailboxVerifier(http, logger);
    }

    public async Task<DiscoverContactsResponse> DiscoverCompanyContactsAsync(Guid userId, DiscoverContactsRequest request, CancellationToken ct = default)
    {
        var companyName = request.CompanyName.Trim();
        var limit = Math.Clamp(request.Limit, 5, 25);
        var sourcesChecked = new List<string>();

        string? domain = CleanDomain(request.CompanyDomain);
        if (string.IsNullOrWhiteSpace(domain) && request.JobId.HasValue)
        {
            var job = await _db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == request.JobId.Value && j.UserId == userId, ct);
            domain = ExtractCompanyDomainFromUrl(job?.CareersUrl) ?? ExtractCompanyDomainFromUrl(job?.JobUrl);
        }
        if (string.IsNullOrWhiteSpace(domain) && request.ApplicationId.HasValue)
        {
            var app = await _db.Applications.AsNoTracking().Include(a => a.Job)
                .FirstOrDefaultAsync(a => a.Id == request.ApplicationId.Value && a.UserId == userId, ct);
            domain = ExtractCompanyDomainFromUrl(app?.Job.CareersUrl) ?? ExtractCompanyDomainFromUrl(app?.Job.JobUrl);
        }
        if (string.IsNullOrWhiteSpace(domain))
        {
            domain = await GetSavedCompanyDomainAsync(userId, companyName, ct);
        }
        if (string.IsNullOrWhiteSpace(domain))
        {
            domain = await ProbeCompanyDomainAsync(companyName, ct);
        }

        var mxHosts = !string.IsNullOrWhiteSpace(domain)
            ? await _verifier.GetMxHostsAsync(domain, ct)
            : new List<string>();
        var hasValidMx = mxHosts.Count > 0;

        var (bouncedEmails, bouncedPatterns) = await GetBouncedInfoForDomainAsync(userId, domain, ct);
        var confirmed = new List<DiscoveredContactDto>();
        var knownEvidence = new List<(string Email, string? Name, string Source)>();

        // 1. Saved Contacts (excluding bounced contacts)
        sourcesChecked.Add("Saved Contacts");
        var normComp = companyName.ToLowerInvariant();
        var savedContacts = await _db.Contacts.AsNoTracking()
            .Where(c => c.UserId == userId && !c.IsDeleted &&
                        (c.CompanyName.ToLower().Contains(normComp) ||
                         (domain != null && c.Email.ToLower().EndsWith("@" + domain.ToLower()))))
            .Take(20)
            .ToListAsync(ct);

        foreach (var c in savedContacts)
        {
            if (bouncedEmails.Contains(c.Email) || (c.Notes != null && c.Notes.Contains("[Bounced", StringComparison.OrdinalIgnoreCase)))
                continue;
            var role = c.Designation ?? c.RelationshipType.ToString();
            confirmed.Add(new DiscoveredContactDto(
                c.Name, c.Email, role, CategorizeRole(role, request.JobTitle),
                c.CompanyName, "Saved Contact", "Saved Contact", c.LinkedInUrl, false, new List<string>()));
            if (!string.IsNullOrWhiteSpace(domain) && c.Email.EndsWith("@" + domain, StringComparison.OrdinalIgnoreCase))
                knownEvidence.Add((c.Email, c.Name, "Saved Contacts"));
        }

        // 2. Gmail Synced History matching @domain (excluding bounced addresses)
        if (!string.IsNullOrWhiteSpace(domain))
        {
            sourcesChecked.Add("Gmail History");
            var domainSuffix = "@" + domain.ToLowerInvariant();
            var gmailMatches = await _db.EmailMessages.AsNoTracking()
                .Where(m => m.UserId == userId &&
                            m.ProviderStatus != "Bounced" &&
                            (m.FromEmail.ToLower().EndsWith(domainSuffix) || m.ToEmail.ToLower().EndsWith(domainSuffix)))
                .OrderByDescending(m => m.SentAt)
                .Take(25)
                .ToListAsync(ct);

            foreach (var msg in gmailMatches)
            {
                var isFrom = msg.FromEmail.EndsWith(domainSuffix, StringComparison.OrdinalIgnoreCase);
                var email = isFrom ? msg.FromEmail : msg.ToEmail;
                if (bouncedEmails.Contains(email)) continue;
                var name = (isFrom ? msg.FromName : msg.ToName) ?? InferNameFromEmail(email);
                if (!IsGenericMailbox(email))
                {
                    confirmed.Add(new DiscoveredContactDto(
                        name, email, "Prior Email Thread", "Same Role",
                        companyName, "Gmail History", "Gmail History", null, false, new List<string>()));
                    knownEvidence.Add((email, isFrom ? msg.FromName : msg.ToName, "Gmail History"));
                }
            }
        }

        // 3. Parallel Public Web Discovery
        var webTasks = new List<Task<List<DiscoveredContactDto>>>();
        if (!string.IsNullOrWhiteSpace(domain))
        {
            sourcesChecked.Add($"Company Website ({domain})");
            webTasks.Add(ScrapeCompanyPublicPagesAsync(companyName, domain, request.JobTitle, ct));
        }
        sourcesChecked.Add("GitHub Public Org");
        webTasks.Add(FetchGitHubOrgPeopleAsync(companyName, domain, request.JobTitle, hasValidMx, ct));
        if (!string.IsNullOrWhiteSpace(_config["JobSearch:GoogleApiKey"]) &&
            !string.IsNullOrWhiteSpace(_config["JobSearch:GoogleCseId"]))
        {
            sourcesChecked.Add("Google Search (LinkedIn Public)");
            webTasks.Add(FetchGooglePublicPeopleAsync(companyName, domain, request.JobTitle, hasValidMx, ct));
        }

        var webResults = await Task.WhenAll(webTasks);
        var webPeople = webResults.SelectMany(x => x).ToList();

        var unverifiedWebPeople = new List<CapturedPersonItem>();
        foreach (var person in webPeople)
        {
            if (!person.EmailIsPatternSuggestion)
            {
                confirmed.Add(person);
                if (!string.IsNullOrWhiteSpace(domain) && person.Email.EndsWith("@" + domain, StringComparison.OrdinalIgnoreCase) && !IsGenericMailbox(person.Email))
                    knownEvidence.Add((person.Email, person.Name, person.Source));
            }
            else
            {
                unverifiedWebPeople.Add(new CapturedPersonItem(person.Name, person.Role, person.LinkedInUrl));
            }
        }

        var (detectedPattern, patternSource, evidenceCount) = DetectPatternWithSource(knownEvidence, domain, bouncedPatterns);
        if (evidenceCount == 0 && hasValidMx && unverifiedWebPeople.Count > 0 && !string.IsNullOrWhiteSpace(domain))
        {
            var probed = await ProbeRealPatternFromSampleAsync(domain, unverifiedWebPeople, ct);
            if (probed.Pattern != EmailPattern.Unknown)
            {
                detectedPattern = probed.Pattern;
                patternSource = probed.Source;
                sourcesChecked.Add(probed.Source);
            }
        }
        if (detectedPattern == EmailPattern.Unknown)
        {
            detectedPattern = PickDefaultNonBouncedPattern(bouncedPatterns);
            patternSource = bouncedPatterns.Count > 0
                ? $"Adjusted Pattern (skipped bounced {string.Join(", ", bouncedPatterns)})"
                : "Default (first.last)";
        }

        var smtpStatus = hasValidMx ? SmtpDomainStatus.Unavailable : SmtpDomainStatus.NoMx;
        var failedContacts = new List<FailedCapturedProfileDto>();

        if (unverifiedWebPeople.Count > 0 && !string.IsNullOrWhiteSpace(domain))
        {
            var eval = await EvaluatePeopleAgainstPatternAsync(
                companyName, domain, request.JobTitle, hasValidMx, detectedPattern,
                unverifiedWebPeople, "Discovery Verification", confirmed, bouncedEmails, ct);
            confirmed.AddRange(eval.Succeeded);
            failedContacts.AddRange(eval.Failed);
            smtpStatus = eval.SmtpStatus;
        }

        var deduped = confirmed
            .Where(c => !string.IsNullOrWhiteSpace(c.Email) && c.Email.Contains('@'))
            .GroupBy(c => c.Email.Trim().ToLowerInvariant())
            .Select(g => g.OrderBy(x => x.EmailIsPatternSuggestion ? 1 : 0).First())
            .OrderBy(c => c.RoleCategory == "HR / Recruiter" ? 0 : c.RoleCategory == "Manager" ? 1 : 2)
            .Take(limit)
            .ToList();

        return new DiscoverContactsResponse(
            companyName,
            domain,
            hasValidMx,
            deduped,
            sourcesChecked,
            PatternToTemplate(detectedPattern, domain),
            patternSource,
            FormatSmtpStatus(smtpStatus),
            failedContacts);
    }

    public async Task<DiscoveredContactDto> ResolveEmailFromNameAsync(ResolveEmailFromNameRequest request, CancellationToken ct = default)
    {
        var domain = CleanDomain(request.CompanyDomain) ?? throw new ArgumentException("Valid company domain is required.");
        var mxHosts = await _verifier.GetMxHostsAsync(domain, ct);
        var hasMx = mxHosts.Count > 0;
        var candidates = GenerateEmailCandidates(request.FullName, domain, EmailPattern.FirstDotLast);
        var primary = candidates.FirstOrDefault() ?? $"contact@{domain}";
        var verificationStatus = hasMx ? "MX Pattern Suggestion" : "Unverified Pattern";
        var isSuggestion = true;

        if (hasMx && candidates.Count > 0)
        {
            var probe = await _verifier.ProbeBatchAsync(domain, candidates, ct);
            var valid = candidates.FirstOrDefault(c => probe.Results.TryGetValue(c, out var o) && o == MailboxCheckOutcome.Valid);
            if (valid is not null)
            {
                primary = valid;
                verificationStatus = "SMTP Verified";
                isSuggestion = false;
            }
            else
            {
                foreach (var c in candidates.Take(3))
                {
                    if (await _verifier.HasGravatarAsync(c, ct))
                    {
                        primary = c;
                        verificationStatus = "Gravatar Verified";
                        isSuggestion = false;
                        break;
                    }
                }
            }
        }

        var role = string.IsNullOrWhiteSpace(request.Role) ? "Employee" : request.Role.Trim();
        return new DiscoveredContactDto(
            request.FullName.Trim(),
            primary,
            role,
            CategorizeRole(role, null),
            request.CompanyName?.Trim() ?? domain,
            "Manual Name Lookup",
            verificationStatus,
            null,
            isSuggestion,
            candidates.Where(c => !c.Equals(primary, StringComparison.OrdinalIgnoreCase)).ToList());
    }

    public async Task<DiscoverContactsResponse> ProcessCapturedContactsAsync(Guid userId, ImportCapturedContactsRequest request, CancellationToken ct = default)
    {
        var companyName = string.IsNullOrWhiteSpace(request.CompanyName) ? "Target Company" : request.CompanyName.Trim();
        string? domain = CleanDomain(request.CompanyDomain)
            ?? await GetSavedCompanyDomainAsync(userId, companyName, ct)
            ?? BuildFallbackDomainSlug(companyName);

        var (bouncedEmails, bouncedPatterns) = await GetBouncedInfoForDomainAsync(userId, domain, ct);
        var sourcesChecked = new List<string> { "Browser Extension Capture" };
        var knownEvidence = new List<(string Email, string? Name, string Source)>();
        var preknownByName = new Dictionary<string, DiscoveredContactDto>(StringComparer.OrdinalIgnoreCase);

        // Collect known @domain emails from fast local DB lookups only (no DNS, SMTP, or website probing during capture)
        if (!string.IsNullOrWhiteSpace(domain))
        {
            var domainSuffix = "@" + domain.ToLowerInvariant();

            var savedContacts = await _db.Contacts.AsNoTracking()
                .Where(c => c.UserId == userId && !c.IsDeleted && c.Email.ToLower().EndsWith(domainSuffix))
                .Take(20)
                .ToListAsync(ct);

            if (savedContacts.Count > 0) sourcesChecked.Add("Saved Contacts");
            foreach (var c in savedContacts)
            {
                if (bouncedEmails.Contains(c.Email) || (c.Notes != null && c.Notes.Contains("[Bounced", StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (!IsGenericMailbox(c.Email))
                    knownEvidence.Add((c.Email, c.Name, "Saved Contacts"));
                preknownByName.TryAdd(NormalizeLookupName(c.Name), new DiscoveredContactDto(
                    c.Name, c.Email, c.Designation ?? c.RelationshipType.ToString(),
                    CategorizeRole(c.Designation ?? "", request.JobTitle),
                    companyName, "Saved Contact", string.Empty, c.LinkedInUrl, false, new List<string>()));
            }

            var gmailMatches = await _db.EmailMessages.AsNoTracking()
                .Where(m => m.UserId == userId &&
                            m.ProviderStatus != "Bounced" &&
                            (m.FromEmail.ToLower().EndsWith(domainSuffix) || m.ToEmail.ToLower().EndsWith(domainSuffix)))
                .OrderByDescending(m => m.SentAt)
                .Take(20)
                .ToListAsync(ct);

            if (gmailMatches.Count > 0) sourcesChecked.Add("Gmail History");
            foreach (var msg in gmailMatches)
            {
                var isFrom = msg.FromEmail.EndsWith(domainSuffix, StringComparison.OrdinalIgnoreCase);
                var email = isFrom ? msg.FromEmail : msg.ToEmail;
                if (bouncedEmails.Contains(email)) continue;
                var name = (isFrom ? msg.FromName : msg.ToName) ?? InferNameFromEmail(email);
                if (!IsGenericMailbox(email))
                {
                    knownEvidence.Add((email, isFrom ? msg.FromName : msg.ToName, "Gmail History"));
                    preknownByName.TryAdd(NormalizeLookupName(name), new DiscoveredContactDto(
                        name, email, "Prior Email Thread", CategorizeRole("Employee", request.JobTitle),
                        companyName, "Gmail History", string.Empty, null, false, new List<string>()));
                }
            }
        }

        // Capture direct mailto: emails reported by the extension as evidence too
        var peopleList = request.People.Take(25).ToList();
        foreach (var p in peopleList)
        {
            if (!string.IsNullOrWhiteSpace(p.Email) && !string.IsNullOrWhiteSpace(domain) &&
                p.Email.EndsWith("@" + domain, StringComparison.OrdinalIgnoreCase) && !IsGenericMailbox(p.Email))
            {
                var (cn, _) = CleanCapturedPerson(p.Name, p.Headline);
                knownEvidence.Add((p.Email.Trim(), cn, "Public Email"));
            }
        }

        var (detectedPattern, patternSource, _) = DetectPatternWithSource(knownEvidence, domain, bouncedPatterns);
        if (detectedPattern == EmailPattern.Unknown)
        {
            detectedPattern = PickDefaultNonBouncedPattern(bouncedPatterns);
            patternSource = bouncedPatterns.Count > 0
                ? $"Adjusted Pattern (skipped bounced {string.Join(", ", bouncedPatterns)})"
                : "Default Pattern (first.last)";
        }

        var contacts = new List<DiscoveredContactDto>();
        foreach (var p in peopleList)
        {
            var (cleanName, cleanRole) = CleanCapturedPerson(p.Name, p.Headline);
            if (string.IsNullOrWhiteSpace(cleanName) || cleanName.Length < 2)
                continue;

            var roleText = string.IsNullOrWhiteSpace(cleanRole) ? "Employee" : cleanRole;
            var roleCat = CategorizeRole(roleText, request.JobTitle);

            if (!string.IsNullOrWhiteSpace(p.Email) && p.Email.Contains('@'))
            {
                contacts.Add(new DiscoveredContactDto(
                    cleanName, p.Email.Trim(), roleText, roleCat, companyName,
                    "Browser Extension Capture", string.Empty, p.ProfileUrl, false, new List<string>()));
                continue;
            }

            if (preknownByName.TryGetValue(NormalizeLookupName(cleanName), out var known))
            {
                contacts.Add(known with
                {
                    Role = string.IsNullOrWhiteSpace(cleanRole) ? known.Role : cleanRole,
                    LinkedInUrl = p.ProfileUrl ?? known.LinkedInUrl,
                    VerificationStatus = string.Empty
                });
                continue;
            }

            if (string.IsNullOrWhiteSpace(domain))
                continue;

            var allCandidates = GenerateEmailCandidates(cleanName, domain, detectedPattern)
                .Where(e => !bouncedEmails.Contains(e))
                .ToList();
            if (allCandidates.Count == 0)
                continue;

            var primaryEmail = allCandidates[0];
            var alts = allCandidates.Skip(1).ToList();
            contacts.Add(new DiscoveredContactDto(
                cleanName,
                primaryEmail,
                roleText,
                roleCat,
                companyName,
                "Browser Extension Capture",
                string.Empty,
                p.ProfileUrl,
                true,
                alts));
        }

        var deduped = contacts
            .GroupBy(c => c.Email.Trim().ToLowerInvariant())
            .Select(g => g.First())
            .OrderBy(c => c.RoleCategory == "HR / Recruiter" ? 0 : c.RoleCategory == "Manager" ? 1 : 2)
            .Take(25)
            .ToList();

        return new DiscoverContactsResponse(
            companyName,
            domain,
            !string.IsNullOrWhiteSpace(domain),
            deduped,
            sourcesChecked,
            PatternToTemplate(detectedPattern, domain),
            patternSource,
            null,
            new List<FailedCapturedProfileDto>());
    }

    private static string? BuildFallbackDomainSlug(string companyName)
    {
        var slug = new string(companyName.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        return slug.Length >= 2 ? $"{slug}.com" : null;
    }

    public async Task<ResolveDomainResponse> ResolveDomainFromWebsiteAsync(Guid userId, ResolveDomainFromWebsiteRequest request, CancellationToken ct = default)
    {
        var companyName = string.IsNullOrWhiteSpace(request.CompanyName) ? "Target Company" : request.CompanyName.Trim();
        var websiteUrl = PickOfficialWebsiteUrl(request.WebsiteUrl, request.CandidateUrls);
        var siteHost = ExtractWebsiteRootHost(websiteUrl);

        var foundEmails = new List<string>();
        var pagesChecked = new List<string>();

        if (request.CapturedEmails is { Count: > 0 })
        {
            foreach (var raw in request.CapturedEmails)
            {
                var cleaned = raw.Trim().ToLowerInvariant();
                if (IsValidBusinessEmailCandidate(cleaned) && !foundEmails.Contains(cleaned, StringComparer.OrdinalIgnoreCase))
                    foundEmails.Add(cleaned);
            }
            if (foundEmails.Count > 0)
                pagesChecked.Add("Browser Active Tab");
        }

        if (!string.IsNullOrWhiteSpace(websiteUrl) && Uri.TryCreate(websiteUrl, UriKind.Absolute, out var baseUri))
        {
            var baseOrigin = $"{baseUri.Scheme}://{baseUri.Authority}";
            var paths = new[] { "", "/contact", "/contact-us", "/support", "/help", "/sales", "/about", "/privacy", "/legal" };

            using var siteCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            siteCts.CancelAfter(TimeSpan.FromSeconds(5));

            var pageTasks = paths.Select(async p =>
            {
                try
                {
                    var target = p == "" && baseUri.AbsolutePath.Length > 1 ? websiteUrl : $"{baseOrigin}{p}";
                    using var req = new HttpRequestMessage(HttpMethod.Get, target);
                    req.Headers.UserAgent.ParseAdd("ReferFlow/1.0");
                    using var resp = await _http.SendAsync(req, siteCts.Token);
                    if (!resp.IsSuccessStatusCode) return (Path: p == "" ? "/" : p, Html: string.Empty);
                    var html = await resp.Content.ReadAsStringAsync(siteCts.Token);
                    return (Path: p == "" ? "/" : p, Html: html);
                }
                catch
                {
                    return (Path: p, Html: string.Empty);
                }
            });

            var pages = await Task.WhenAll(pageTasks);
            foreach (var page in pages)
            {
                if (string.IsNullOrWhiteSpace(page.Html)) continue;
                pagesChecked.Add(page.Path);
                foreach (var email in ExtractAllEmailsFromHtml(page.Html))
                {
                    if (!foundEmails.Contains(email, StringComparer.OrdinalIgnoreCase))
                        foundEmails.Add(email);
                }
            }
        }

        // Score domains from extracted sales/support/contact/customer emails
        var slug = new string(companyName.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        var domainScores = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var em in foundEmails)
        {
            var parts = em.Split('@');
            if (parts.Length != 2) continue;
            var local = parts[0];
            var dom = parts[1];
            if (ThirdPartyEmailDomains.Contains(dom)) continue;

            var score = SalesAndSupportPrefixes.Contains(local) ? 4 : 2;
            if (!string.IsNullOrWhiteSpace(slug) && dom.Replace(".", "").Contains(slug, StringComparison.OrdinalIgnoreCase))
                score += 3;
            if (!string.IsNullOrWhiteSpace(siteHost) && dom.Equals(siteHost, StringComparison.OrdinalIgnoreCase))
                score += 2;

            domainScores[dom] = domainScores.GetValueOrDefault(dom) + score;
        }

        string? resolvedDomain = null;
        string domainSource;
        bool hasValidMx = false;

        foreach (var candidateDom in domainScores.OrderByDescending(kv => kv.Value).Select(kv => kv.Key))
        {
            var mx = await _verifier.GetMxHostsAsync(candidateDom, ct);
            if (mx.Count > 0)
            {
                resolvedDomain = candidateDom;
                hasValidMx = true;
                break;
            }
            resolvedDomain ??= candidateDom;
        }

        if (!string.IsNullOrWhiteSpace(resolvedDomain))
        {
            var sample = foundEmails.FirstOrDefault(e => e.EndsWith("@" + resolvedDomain, StringComparison.OrdinalIgnoreCase));
            domainSource = sample is not null
                ? $"Official website email ({sample})"
                : $"Official website ({websiteUrl ?? siteHost})";
        }
        else if (!string.IsNullOrWhiteSpace(siteHost))
        {
            resolvedDomain = siteHost;
            var mx = await _verifier.GetMxHostsAsync(siteHost, ct);
            hasValidMx = mx.Count > 0;
            domainSource = $"Official website host ({siteHost})";
        }
        else
        {
            domainSource = "No domain detected";
        }

        if (!string.IsNullOrWhiteSpace(resolvedDomain))
        {
            var canonicalUrl = string.Equals(resolvedDomain, siteHost, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(websiteUrl)
                ? websiteUrl
                : $"https://{resolvedDomain}";
            await SaveCompanyWebsiteDomainAsync(userId, companyName, canonicalUrl, ct);
        }

        return new ResolveDomainResponse(
            companyName,
            resolvedDomain,
            websiteUrl,
            hasValidMx,
            domainSource,
            foundEmails.Take(10).ToList(),
            pagesChecked.Distinct().ToList());
    }

    private async Task<string?> GetSavedCompanyDomainAsync(Guid userId, string companyName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(companyName)) return null;
        var norm = companyName.Trim().ToLowerInvariant();
        var comp = await _db.Companies.AsNoTracking()
            .FirstOrDefaultAsync(c => c.UserId == userId && (c.NormalizedName == norm || c.Name.ToLower() == norm), ct);
        return ExtractWebsiteRootHost(comp?.Website);
    }

    private async Task SaveCompanyWebsiteDomainAsync(Guid userId, string companyName, string websiteUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(companyName) || string.IsNullOrWhiteSpace(websiteUrl)) return;
        var norm = companyName.Trim().ToLowerInvariant();
        var comp = await _db.Companies
            .FirstOrDefaultAsync(c => c.UserId == userId && (c.NormalizedName == norm || c.Name.ToLower() == norm), ct);
        if (comp is not null)
        {
            comp.Website = websiteUrl;
            await _db.SaveChangesAsync(ct);
        }
    }

    private static string? PickOfficialWebsiteUrl(string? websiteUrl, List<string>? candidateUrls)
    {
        var all = new List<string>();
        if (!string.IsNullOrWhiteSpace(websiteUrl)) all.Add(websiteUrl.Trim());
        if (candidateUrls is { Count: > 0 }) all.AddRange(candidateUrls.Where(u => !string.IsNullOrWhiteSpace(u)));

        foreach (var raw in all)
        {
            var candidate = raw.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? raw : $"https://{raw}";
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)) continue;
            var host = uri.Host.ToLowerInvariant();
            if (AggregatorDomains.Any(a => host.EndsWith(a, StringComparison.OrdinalIgnoreCase)) ||
                host.Contains("wikipedia.org") || host.Contains("crunchbase.com") || host.Contains("google."))
            {
                continue;
            }
            return uri.ToString();
        }
        return null;
    }

    private static string? ExtractWebsiteRootHost(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return null;
        var s = rawUrl.Trim();
        if (!s.StartsWith("http", StringComparison.OrdinalIgnoreCase)) s = $"https://{s}";
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return CleanDomain(rawUrl);

        var host = uri.Host.ToLowerInvariant();
        foreach (var prefix in new[] { "www.", "support.", "help.", "docs.", "shop.", "store.", "blog.", "careers.", "jobs." })
        {
            if (host.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                host = host[prefix.Length..];
                break;
            }
        }
        return host.Contains('.') ? host : null;
    }

    private static List<string> ExtractAllEmailsFromHtml(string html)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Decode Cloudflare data-cfemail spans
        foreach (Match cf in Regex.Matches(html, @"data-cfemail=[""']([0-9a-fA-F]+)[""']", RegexOptions.IgnoreCase))
        {
            var decoded = DecodeCloudflareEmail(cf.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(decoded) && IsValidBusinessEmailCandidate(decoded))
                found.Add(decoded);
        }

        // 2. Decode HTML entities and common [at]/[dot] obfuscations
        var normalized = html
            .Replace("&#64;", "@", StringComparison.OrdinalIgnoreCase)
            .Replace("&#x40;", "@", StringComparison.OrdinalIgnoreCase)
            .Replace("&commat;", "@", StringComparison.OrdinalIgnoreCase);
        normalized = Regex.Replace(normalized, @"\s*(\[at\]|\(at\))\s*", "@", RegexOptions.IgnoreCase);
        normalized = Regex.Replace(normalized, @"\s*(\[dot\]|\(dot\))\s*", ".", RegexOptions.IgnoreCase);

        // 3. Extract mailto: and plain emails across the full page
        foreach (Match m in Regex.Matches(normalized, @"\b([a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,24})\b"))
        {
            var email = m.Groups[1].Value.Trim().ToLowerInvariant();
            if (IsValidBusinessEmailCandidate(email))
                found.Add(email);
        }

        return found.ToList();
    }

    private static string? DecodeCloudflareEmail(string hex)
    {
        try
        {
            if (hex.Length < 4 || hex.Length % 2 != 0) return null;
            var key = Convert.ToByte(hex[..2], 16);
            var sb = new StringBuilder((hex.Length - 2) / 2);
            for (var i = 2; i < hex.Length; i += 2)
            {
                var b = (byte)(Convert.ToByte(hex.Substring(i, 2), 16) ^ key);
                sb.Append((char)b);
            }
            return sb.ToString().Trim().ToLowerInvariant();
        }
        catch
        {
            return null;
        }
    }

    private static bool IsValidBusinessEmailCandidate(string email)
    {
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@') || email.Length > 100)
            return false;
        var parts = email.Split('@');
        if (parts.Length != 2) return false;
        var dom = parts[1];
        if (!dom.Contains('.')) return false;
        var ext = dom.Split('.')[^1];
        if (ext is "png" or "jpg" or "jpeg" or "gif" or "svg" or "webp" or "css" or "js" or "woff" or "woff2" or "ico")
            return false;
        return !ThirdPartyEmailDomains.Contains(dom);
    }

    public async Task<DiscoverContactsResponse> RetryFailedContactsAsync(Guid userId, RetryFailedContactsRequest request, CancellationToken ct = default)
    {
        var companyName = string.IsNullOrWhiteSpace(request.CompanyName) ? "Target Company" : request.CompanyName.Trim();
        var domain = CleanDomain(request.CompanyDomain) ?? await ProbeCompanyDomainAsync(companyName, ct);
        var mxHosts = !string.IsNullOrWhiteSpace(domain) ? await _verifier.GetMxHostsAsync(domain, ct) : new List<string>();
        var hasValidMx = mxHosts.Count > 0;

        var (bouncedEmails, bouncedPatterns) = await GetBouncedInfoForDomainAsync(userId, domain, ct);
        var sourcesChecked = new List<string> { "Alt Name Splits & All Patterns", "Gravatar Lookup", "GitHub Commit & Profile Search" };
        var succeeded = new List<DiscoveredContactDto>();
        var remaining = request.FailedProfiles.ToList();
        var smtpStatus = hasValidMx ? SmtpDomainStatus.Unavailable : SmtpDomainStatus.NoMx;
        var winningPattern = EmailPattern.Unknown;

        // Approach 1: Generate both pattern candidates across ALL alternate name splits for each failed profile, and test via SMTP
        var candidateMap = new Dictionary<FailedCapturedProfileDto, List<string>>();
        var allSmtpCandidates = new List<string>();

        if (!string.IsNullOrWhiteSpace(domain))
        {
            foreach (var fp in remaining)
            {
                var (cleanName, _) = CleanCapturedPerson(fp.Name, fp.RawHeadline);
                var variants = NormalizeNameVariants(cleanName);
                var perPerson = new List<string>();

                foreach (var v in variants)
                {
                    foreach (var pat in PatternSearchOrder)
                    {
                        var em = FormatEmail(v.First, v.Last, domain, pat);
                        if (!string.IsNullOrWhiteSpace(em) &&
                            !em.Equals(fp.TestedEmail, StringComparison.OrdinalIgnoreCase) &&
                            !bouncedEmails.Contains(em) &&
                            !perPerson.Contains(em, StringComparer.OrdinalIgnoreCase))
                        {
                            perPerson.Add(em);
                        }
                    }
                }

                // Also try primary name with alternative formats not already tested
                candidateMap[fp] = perPerson;
                allSmtpCandidates.AddRange(perPerson);
            }
        }

        if (hasValidMx && !string.IsNullOrWhiteSpace(domain) && allSmtpCandidates.Count > 0)
        {
            var probe = await _verifier.ProbeBatchAsync(domain, allSmtpCandidates.Distinct(StringComparer.OrdinalIgnoreCase).Take(60).ToList(), ct);
            smtpStatus = probe.SmtpStatus;

            if (probe.SmtpStatus == SmtpDomainStatus.StrictReachable)
            {
                var stillPending = new List<FailedCapturedProfileDto>();
                foreach (var fp in remaining)
                {
                    var candidates = candidateMap.GetValueOrDefault(fp) ?? new List<string>();
                    var matched = candidates.FirstOrDefault(em => probe.Results.TryGetValue(em, out var res) && res == MailboxCheckOutcome.Valid);
                    if (matched is not null)
                    {
                        var detected = InferPatternFromMatch(fp.Name, matched, domain);
                        if (detected != EmailPattern.Unknown) winningPattern = detected;

                        succeeded.Add(new DiscoveredContactDto(
                            fp.Name,
                            matched,
                            fp.Role,
                            CategorizeRole(fp.Role, request.JobTitle),
                            companyName,
                            "Retry: Alt Pattern + Name Split",
                            "SMTP Verified (Alt Pattern)",
                            fp.LinkedInUrl,
                            false,
                            candidates.Where(c => !c.Equals(matched, StringComparison.OrdinalIgnoreCase)).Take(4).ToList()));
                    }
                    else
                    {
                        stillPending.Add(fp);
                    }
                }
                remaining = stillPending;
            }
        }

        // Approach 2: Gravatar HTTP check across top candidates for remaining failed profiles
        if (remaining.Count > 0 && !string.IsNullOrWhiteSpace(domain))
        {
            var gravatarTasks = remaining.Select(async fp =>
            {
                var checks = new List<string>();
                if (!string.IsNullOrWhiteSpace(fp.TestedEmail)) checks.Add(fp.TestedEmail);
                checks.AddRange((candidateMap.GetValueOrDefault(fp) ?? new List<string>()).Take(4));

                foreach (var candidate in checks.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (await _verifier.HasGravatarAsync(candidate, ct))
                        return (Profile: fp, MatchedEmail: candidate);
                }
                return (Profile: fp, MatchedEmail: (string?)null);
            });

            var gResults = await Task.WhenAll(gravatarTasks);
            var stillPending = new List<FailedCapturedProfileDto>();
            foreach (var r in gResults)
            {
                if (r.MatchedEmail is not null)
                {
                    var detected = InferPatternFromMatch(r.Profile.Name, r.MatchedEmail, domain);
                    if (detected != EmailPattern.Unknown) winningPattern = detected;

                    succeeded.Add(new DiscoveredContactDto(
                        r.Profile.Name,
                        r.MatchedEmail,
                        r.Profile.Role,
                        CategorizeRole(r.Profile.Role, request.JobTitle),
                        companyName,
                        "Retry: Gravatar Lookup",
                        "Gravatar Verified (Alt Approach)",
                        r.Profile.LinkedInUrl,
                        false,
                        (candidateMap.GetValueOrDefault(r.Profile) ?? new List<string>())
                            .Where(c => !c.Equals(r.MatchedEmail, StringComparison.OrdinalIgnoreCase)).Take(4).ToList()));
                }
                else
                {
                    stillPending.Add(r.Profile);
                }
            }
            remaining = stillPending;
        }

        // Approach 3: GitHub public user & recent push commit author email lookup
        if (remaining.Count > 0 && !string.IsNullOrWhiteSpace(domain))
        {
            var stillPending = new List<FailedCapturedProfileDto>();
            using var sem = new SemaphoreSlim(3);
            var ghTasks = remaining.Take(10).Select(async fp =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    var ghEmail = await FindGitHubPersonEmailAsync(fp.Name, companyName, domain, ct);
                    return (Profile: fp, Email: ghEmail);
                }
                finally
                {
                    sem.Release();
                }
            });

            var ghResults = await Task.WhenAll(ghTasks);
            var checkedSet = new HashSet<FailedCapturedProfileDto>();
            foreach (var r in ghResults)
            {
                checkedSet.Add(r.Profile);
                if (!string.IsNullOrWhiteSpace(r.Email))
                {
                    succeeded.Add(new DiscoveredContactDto(
                        r.Profile.Name,
                        r.Email,
                        r.Profile.Role,
                        CategorizeRole(r.Profile.Role, request.JobTitle),
                        companyName,
                        "Retry: GitHub Public Commits",
                        "GitHub Verified",
                        r.Profile.LinkedInUrl,
                        false,
                        new List<string>()));
                }
                else
                {
                    stillPending.Add(r.Profile);
                }
            }
            stillPending.AddRange(remaining.Where(fp => !checkedSet.Contains(fp)));
            remaining = stillPending;
        }

        // Approach 4: Alternate corporate domain TLD/prefix probing (.io, .ai, .co, .dev, get{slug}.com, {slug}hq.com, .in)
        if (remaining.Count > 0)
        {
            var altDomains = await FindAlternateCompanyDomainsAsync(companyName, domain, ct);
            if (altDomains.Count > 0)
            {
                sourcesChecked.Add($"Alt Domains ({string.Join(", ", altDomains)})");
                foreach (var altDom in altDomains)
                {
                    if (remaining.Count == 0) break;
                    var altCandidates = new Dictionary<FailedCapturedProfileDto, List<string>>();
                    var probeEmails = new List<string>();

                    foreach (var fp in remaining)
                    {
                        var cands = GenerateEmailCandidates(fp.Name, altDom, EmailPattern.FirstDotLast);
                        altCandidates[fp] = cands;
                        probeEmails.AddRange(cands.Take(4));
                    }

                    var altProbe = await _verifier.ProbeBatchAsync(altDom, probeEmails.Distinct().Take(35).ToList(), ct);
                    var stillPending = new List<FailedCapturedProfileDto>();
                    foreach (var fp in remaining)
                    {
                        var cands = altCandidates.GetValueOrDefault(fp) ?? new List<string>();
                        var hit = altProbe.SmtpStatus == SmtpDomainStatus.StrictReachable
                            ? cands.FirstOrDefault(c => altProbe.Results.TryGetValue(c, out var o) && o == MailboxCheckOutcome.Valid)
                            : null;

                        if (hit is null)
                        {
                            foreach (var c in cands.Take(2))
                            {
                                if (await _verifier.HasGravatarAsync(c, ct)) { hit = c; break; }
                            }
                        }

                        if (hit is not null)
                        {
                            succeeded.Add(new DiscoveredContactDto(
                                fp.Name,
                                hit,
                                fp.Role,
                                CategorizeRole(fp.Role, request.JobTitle),
                                companyName,
                                $"Retry: Alt Domain ({altDom})",
                                $"Verified on {altDom}",
                                fp.LinkedInUrl,
                                false,
                                cands.Where(c => !c.Equals(hit, StringComparison.OrdinalIgnoreCase)).Take(4).ToList()));
                        }
                        else
                        {
                            stillPending.Add(fp);
                        }
                    }
                    remaining = stillPending;
                }
            }
        }

        // Optional explicit fallback ONLY if user asked for best pattern guesses when server is Catch-All or SMTP-Blocked
        if (request.AllowPatternFallback && remaining.Count > 0 && hasValidMx && !string.IsNullOrWhiteSpace(domain) &&
            smtpStatus is SmtpDomainStatus.CatchAll or SmtpDomainStatus.Blocked or SmtpDomainStatus.Unavailable)
        {
            var requestedFallback = winningPattern != EmailPattern.Unknown ? winningPattern : ParsePatternTemplate(request.PreviouslyTestedPattern);
            var fallbackPattern = bouncedPatterns.Contains(requestedFallback)
                ? PickDefaultNonBouncedPattern(bouncedPatterns)
                : requestedFallback;
            var fallbackList = new List<FailedCapturedProfileDto>();
            foreach (var fp in remaining)
            {
                var baseCands = GenerateEmailCandidates(fp.Name, domain, fallbackPattern);
                var variantCands = candidateMap.GetValueOrDefault(fp) ?? new List<string>();
                var cands = baseCands
                    .Concat(variantCands)
                    .Where(c => !string.IsNullOrWhiteSpace(c) && !bouncedEmails.Contains(c))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(4)
                    .ToList();
                var best = cands.FirstOrDefault() ?? (fp.TestedEmail is not null && !bouncedEmails.Contains(fp.TestedEmail) ? fp.TestedEmail : null);
                if (!string.IsNullOrWhiteSpace(best))
                {
                    succeeded.Add(new DiscoveredContactDto(
                        fp.Name,
                        best,
                        fp.Role,
                        CategorizeRole(fp.Role, request.JobTitle),
                        companyName,
                        "Pattern Match (Unverified Catch-All)",
                        smtpStatus == SmtpDomainStatus.CatchAll ? "Catch-All Pattern Match" : "MX Pattern Guess (SMTP Blocked)",
                        fp.LinkedInUrl,
                        true,
                        cands.Where(c => !c.Equals(best, StringComparison.OrdinalIgnoreCase)).Take(2).ToList()));
                }
                else
                {
                    fallbackList.Add(fp);
                }
            }
            remaining = fallbackList;
        }
        else
        {
            // Refresh failure reason so user knows all alternate approaches were exhausted
            remaining = remaining.Select(fp => fp with
            {
                FailureReason = smtpStatus switch
                {
                    SmtpDomainStatus.CatchAll => "Tested alt patterns, Gravatar, GitHub & alt domains — primary mail server is Catch-All (unprovable via SMTP)",
                    SmtpDomainStatus.Blocked or SmtpDomainStatus.Unavailable => "Tested alt patterns, Gravatar, GitHub & alt domains — mail server blocks SMTP probes",
                    SmtpDomainStatus.NoMx => "Tested alt patterns, Gravatar, GitHub & alt domains — no valid MX domain found",
                    _ => "Tested all patterns, alternate name splits, Gravatar, GitHub & alt domains — no active mailbox matched"
                }
            }).ToList();
        }

        var finalDomain = domain;
        var finalPattern = winningPattern != EmailPattern.Unknown
            ? PatternToTemplate(winningPattern, finalDomain)
            : request.PreviouslyTestedPattern;

        return new DiscoverContactsResponse(
            companyName,
            finalDomain,
            hasValidMx,
            succeeded,
            sourcesChecked,
            finalPattern,
            winningPattern != EmailPattern.Unknown ? "Alt Approach Discovery" : null,
            FormatSmtpStatus(smtpStatus),
            remaining);
    }

    private async Task<(HashSet<string> BouncedEmails, HashSet<EmailPattern> BouncedPatterns)> GetBouncedInfoForDomainAsync(
        Guid userId, string? domain, CancellationToken ct)
    {
        var bouncedEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var bouncedPatterns = new HashSet<EmailPattern>();
        var domainSuffix = string.IsNullOrWhiteSpace(domain) ? null : "@" + domain.ToLowerInvariant();

        var bouncedContacts = await _db.Contacts.AsNoTracking()
            .Where(c => c.UserId == userId && !c.IsDeleted &&
                        c.Notes != null && c.Notes.Contains("[Bounced") &&
                        (domainSuffix == null || c.Email.ToLower().EndsWith(domainSuffix)))
            .Select(c => new { c.Name, c.Email })
            .ToListAsync(ct);

        foreach (var bc in bouncedContacts)
        {
            bouncedEmails.Add(bc.Email.Trim());
            if (!string.IsNullOrWhiteSpace(domain))
            {
                var pat = InferPatternFromMatch(bc.Name, bc.Email, domain);
                if (pat != EmailPattern.Unknown) bouncedPatterns.Add(pat);
            }
        }

        var bouncedAppContacts = await _db.ApplicationContacts.AsNoTracking()
            .Include(ac => ac.Contact)
            .Where(ac => ac.UserId == userId &&
                         ac.OutreachStatus == Domain.Enums.ContactOutreachStatus.Bounced &&
                         (domainSuffix == null || ac.Contact.Email.ToLower().EndsWith(domainSuffix)))
            .Select(ac => new { ac.Contact.Name, ac.Contact.Email })
            .ToListAsync(ct);

        foreach (var bac in bouncedAppContacts)
        {
            bouncedEmails.Add(bac.Email.Trim());
            if (!string.IsNullOrWhiteSpace(domain))
            {
                var pat = InferPatternFromMatch(bac.Name, bac.Email, domain);
                if (pat != EmailPattern.Unknown) bouncedPatterns.Add(pat);
            }
        }

        return (bouncedEmails, bouncedPatterns);
    }

    private static EmailPattern PickDefaultNonBouncedPattern(HashSet<EmailPattern> bouncedPatterns)
    {
        foreach (var pat in PatternSearchOrder)
        {
            if (!bouncedPatterns.Contains(pat))
                return pat;
        }
        return EmailPattern.FirstDotLast;
    }

    private async Task<(List<DiscoveredContactDto> Succeeded, List<FailedCapturedProfileDto> Failed, SmtpDomainStatus SmtpStatus)> EvaluatePeopleAgainstPatternAsync(
        string companyName,
        string? domain,
        string? jobTitle,
        bool hasValidMx,
        EmailPattern detectedPattern,
        List<CapturedPersonItem> people,
        string defaultSource,
        List<DiscoveredContactDto> knownMatches,
        HashSet<string>? bouncedEmails,
        CancellationToken ct)
    {
        var succeeded = new List<DiscoveredContactDto>();
        var failed = new List<FailedCapturedProfileDto>();
        var knownByNormName = knownMatches
            .GroupBy(k => NormalizeLookupName(k.Name))
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var candidatesToTest = new List<(CapturedPersonItem Raw, string CleanName, string Role, string RoleCat, string PrimaryEmail, List<string> Alts)>();

        foreach (var p in people)
        {
            var (cleanName, cleanRole) = CleanCapturedPerson(p.Name, p.Headline);
            var roleText = string.IsNullOrWhiteSpace(cleanRole) ? "Employee" : cleanRole;
            var roleCat = CategorizeRole(roleText, jobTitle);

            if (string.IsNullOrWhiteSpace(cleanName) || cleanName.Length < 2)
                continue;

            // 1. Direct email from page mailto:
            if (!string.IsNullOrWhiteSpace(p.Email) && p.Email.Contains('@'))
            {
                succeeded.Add(new DiscoveredContactDto(
                    cleanName, p.Email.Trim(), roleText, roleCat, companyName,
                    defaultSource, "Public Email", p.ProfileUrl, false, new List<string>()));
                continue;
            }

            // 2. Exact match already known from Saved Contacts / Gmail History / Company Website
            if (knownByNormName.TryGetValue(NormalizeLookupName(cleanName), out var known))
            {
                succeeded.Add(known with
                {
                    Role = string.IsNullOrWhiteSpace(cleanRole) ? known.Role : cleanRole,
                    LinkedInUrl = p.ProfileUrl ?? known.LinkedInUrl
                });
                continue;
            }

            if (string.IsNullOrWhiteSpace(domain) || !hasValidMx)
            {
                failed.Add(new FailedCapturedProfileDto(
                    cleanName, roleText, roleCat, companyName, p.ProfileUrl,
                    !string.IsNullOrWhiteSpace(domain) ? GenerateEmailCandidates(cleanName, domain, detectedPattern).FirstOrDefault() : null,
                    "No valid corporate domain / DNS MX records",
                    p.Headline));
                continue;
            }

            var nameVariants = NormalizeNameVariants(cleanName);
            if (nameVariants.Count == 0 || string.IsNullOrEmpty(nameVariants[0].Last))
            {
                failed.Add(new FailedCapturedProfileDto(
                    cleanName, roleText, roleCat, companyName, p.ProfileUrl, null,
                    "Could not parse first & last name for domain pattern",
                    p.Headline));
                continue;
            }

            var primaryEmail = FormatEmail(nameVariants[0].First, nameVariants[0].Last, domain, detectedPattern);
            if (bouncedEmails is not null && bouncedEmails.Contains(primaryEmail))
            {
                failed.Add(new FailedCapturedProfileDto(
                    cleanName, roleText, roleCat, companyName, p.ProfileUrl,
                    primaryEmail, "Previously bounced via Gmail (550)", p.Headline));
                continue;
            }
            var allAlts = GenerateEmailCandidates(cleanName, domain, detectedPattern)
                .Where(e => !e.Equals(primaryEmail, StringComparison.OrdinalIgnoreCase))
                .ToList();

            candidatesToTest.Add((p, cleanName, roleText, roleCat, primaryEmail, allAlts));
        }

        if (candidatesToTest.Count == 0 || string.IsNullOrWhiteSpace(domain))
            return (succeeded, failed, hasValidMx ? SmtpDomainStatus.Unavailable : SmtpDomainStatus.NoMx);

        var emailsToProbe = candidatesToTest.Select(x => x.PrimaryEmail).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var probeResult = await _verifier.ProbeBatchAsync(domain, emailsToProbe, ct);

        // For candidates not proven Valid via SMTP, check Gravatar in parallel (bounded) as secondary proof
        var gravatarMatches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var needGravatar = candidatesToTest
            .Where(x => !probeResult.Results.TryGetValue(x.PrimaryEmail, out var outc) || outc != MailboxCheckOutcome.Valid)
            .Select(x => x.PrimaryEmail)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (needGravatar.Count > 0)
        {
            using var sem = new SemaphoreSlim(5);
            var gTasks = needGravatar.Select(async email =>
            {
                await sem.WaitAsync(ct);
                try { return (Email: email, Hit: await _verifier.HasGravatarAsync(email, ct)); }
                finally { sem.Release(); }
            });
            foreach (var res in await Task.WhenAll(gTasks))
            {
                if (res.Hit) gravatarMatches.Add(res.Email);
            }
        }

        foreach (var item in candidatesToTest)
        {
            var outcome = probeResult.Results.GetValueOrDefault(item.PrimaryEmail, MailboxCheckOutcome.Blocked);

            if (outcome == MailboxCheckOutcome.Valid)
            {
                succeeded.Add(new DiscoveredContactDto(
                    item.CleanName, item.PrimaryEmail, item.Role, item.RoleCat, companyName,
                    defaultSource, "SMTP Verified", item.Raw.ProfileUrl, false, item.Alts));
            }
            else if (gravatarMatches.Contains(item.PrimaryEmail))
            {
                succeeded.Add(new DiscoveredContactDto(
                    item.CleanName, item.PrimaryEmail, item.Role, item.RoleCat, companyName,
                    defaultSource, "Gravatar Verified", item.Raw.ProfileUrl, false, item.Alts));
            }
            else
            {
                var reason = outcome switch
                {
                    MailboxCheckOutcome.Rejected => $"Mailbox rejected by server (550) for {item.PrimaryEmail}",
                    MailboxCheckOutcome.CatchAll => "Mail server is Catch-All (cannot confirm individual inbox)",
                    MailboxCheckOutcome.NoMx => "Domain has no valid DNS MX records",
                    _ => "Mail server blocked/throttled SMTP check"
                };

                failed.Add(new FailedCapturedProfileDto(
                    item.CleanName, item.Role, item.RoleCat, companyName, item.Raw.ProfileUrl,
                    item.PrimaryEmail, reason, item.Raw.Headline));
            }
        }

        return (succeeded, failed, probeResult.SmtpStatus);
    }

    private async Task<(EmailPattern Pattern, string Source)> ProbeRealPatternFromSampleAsync(
        string domain, List<CapturedPersonItem> people, CancellationToken ct)
    {
        var sampleCandidates = new List<(EmailPattern Pattern, string Email)>();
        foreach (var p in people)
        {
            var (cn, _) = CleanCapturedPerson(p.Name, p.Headline);
            var variants = NormalizeNameVariants(cn);
            if (variants.Count == 0 || string.IsNullOrEmpty(variants[0].Last)) continue;

            foreach (var pat in PatternSearchOrder)
            {
                var em = FormatEmail(variants[0].First, variants[0].Last, domain, pat);
                if (!string.IsNullOrWhiteSpace(em))
                    sampleCandidates.Add((pat, em));
            }

            if (sampleCandidates.Count >= 14) break; // Up to 2 sample people * 7 patterns = 14 checks max
        }

        if (sampleCandidates.Count == 0)
            return (EmailPattern.Unknown, "Default Pattern");

        var probe = await _verifier.ProbeBatchAsync(domain, sampleCandidates.Select(x => x.Email).Distinct().ToList(), ct);
        if (probe.SmtpStatus == SmtpDomainStatus.StrictReachable)
        {
            var hit = sampleCandidates.FirstOrDefault(x => probe.Results.TryGetValue(x.Email, out var o) && o == MailboxCheckOutcome.Valid);
            if (hit != default)
                return (hit.Pattern, "Live SMTP Pattern Probe");
        }

        // Gravatar check on first person's top patterns if SMTP wasn't strict
        foreach (var item in sampleCandidates.Take(7))
        {
            if (await _verifier.HasGravatarAsync(item.Email, ct))
                return (item.Pattern, "Gravatar Pattern Probe");
        }

        return (EmailPattern.Unknown, "Default Pattern");
    }

    private async Task<string?> FindGitHubPersonEmailAsync(string fullName, string companyName, string domain, CancellationToken ct)
    {
        try
        {
            var (cleanName, _) = CleanCapturedPerson(fullName, null);
            if (string.IsNullOrWhiteSpace(cleanName)) return null;

            using var sReq = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/search/users?q={Uri.EscapeDataString($"\"{cleanName}\"")}+in:name&per_page=3");
            sReq.Headers.UserAgent.ParseAdd("ReferFlow/1.0");
            using var sResp = await _http.SendAsync(sReq, ct);
            if (!sResp.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await sResp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("items", out var items)) return null;

            var domainSuffix = "@" + domain.ToLowerInvariant();
            foreach (var item in items.EnumerateArray())
            {
                var login = item.TryGetProperty("login", out var lEl) ? lEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(login)) continue;

                // Check public user profile first
                using var uReq = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/users/{Uri.EscapeDataString(login)}");
                uReq.Headers.UserAgent.ParseAdd("ReferFlow/1.0");
                using var uResp = await _http.SendAsync(uReq, ct);
                if (uResp.IsSuccessStatusCode)
                {
                    using var uDoc = JsonDocument.Parse(await uResp.Content.ReadAsStringAsync(ct));
                    var root = uDoc.RootElement;
                    var ghEmail = root.TryGetProperty("email", out var eEl) ? eEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(ghEmail) && ghEmail.EndsWith(domainSuffix, StringComparison.OrdinalIgnoreCase))
                        return ghEmail.Trim().ToLowerInvariant();
                }

                // Check recent public push events for corporate commit email matching @domain
                using var evReq = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/users/{Uri.EscapeDataString(login)}/events/public?per_page=10");
                evReq.Headers.UserAgent.ParseAdd("ReferFlow/1.0");
                using var evResp = await _http.SendAsync(evReq, ct);
                if (!evResp.IsSuccessStatusCode) continue;

                using var evDoc = JsonDocument.Parse(await evResp.Content.ReadAsStringAsync(ct));
                foreach (var ev in evDoc.RootElement.EnumerateArray())
                {
                    if (!ev.TryGetProperty("payload", out var payload) || !payload.TryGetProperty("commits", out var commits))
                        continue;
                    foreach (var commit in commits.EnumerateArray())
                    {
                        if (!commit.TryGetProperty("author", out var author) || !author.TryGetProperty("email", out var emEl))
                            continue;
                        var em = emEl.GetString();
                        if (!string.IsNullOrWhiteSpace(em) &&
                            !em.Contains("users.noreply.github.com", StringComparison.OrdinalIgnoreCase) &&
                            em.EndsWith(domainSuffix, StringComparison.OrdinalIgnoreCase))
                        {
                            return em.Trim().ToLowerInvariant();
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore GitHub rate limits / transient errors
        }
        return null;
    }

    private async Task<List<string>> FindAlternateCompanyDomainsAsync(string companyName, string? primaryDomain, CancellationToken ct)
    {
        var slug = new string(companyName.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        if (string.IsNullOrWhiteSpace(slug)) return new List<string>();

        var candidates = new[]
        {
            $"{slug}.com", $"{slug}.io", $"{slug}.ai", $"{slug}.co", $"{slug}.dev",
            $"get{slug}.com", $"{slug}hq.com", $"{slug}.in", $"{slug}.org"
        }
        .Where(d => !d.Equals(primaryDomain, StringComparison.OrdinalIgnoreCase))
        .ToList();

        var found = new List<string>();
        foreach (var dom in candidates)
        {
            var mx = await _verifier.GetMxHostsAsync(dom, ct);
            if (mx.Count > 0)
            {
                found.Add(dom);
                if (found.Count >= 2) break;
            }
        }
        return found;
    }

    private static (EmailPattern Pattern, string Source, int EvidenceCount) DetectPatternWithSource(
        List<(string Email, string? Name, string Source)> evidence,
        string? domain,
        HashSet<EmailPattern>? bouncedPatterns = null)
    {
        if (evidence.Count == 0 || string.IsNullOrWhiteSpace(domain))
            return (EmailPattern.Unknown, "Default", 0);

        var scores = new Dictionary<EmailPattern, int>();
        var strongPatterns = new HashSet<EmailPattern>();
        var sourceCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in evidence)
        {
            if (string.IsNullOrWhiteSpace(item.Email) || !item.Email.Contains('@') || IsGenericMailbox(item.Email))
                continue;

            var inferred = EmailPattern.Unknown;
            var weight = 1;

            if (!string.IsNullOrWhiteSpace(item.Name))
            {
                inferred = InferPatternFromMatch(item.Name, item.Email, domain);
                if (inferred != EmailPattern.Unknown)
                {
                    weight = 3;
                    strongPatterns.Add(inferred);
                }
            }

            if (inferred == EmailPattern.Unknown)
            {
                var local = item.Email.Split('@')[0].ToLowerInvariant();
                if (local.Contains('.'))
                {
                    var parts = local.Split('.', StringSplitOptions.RemoveEmptyEntries);
                    inferred = parts.Length >= 2 && parts[^1].Length == 1
                        ? EmailPattern.FirstDotLastInitial
                        : EmailPattern.FirstDotLast;
                }
            }

            if (inferred != EmailPattern.Unknown)
            {
                // Ignore weak nameless heuristic evidence if that pattern already bounced for this domain
                if (bouncedPatterns is not null && bouncedPatterns.Contains(inferred) && weight < 3)
                    continue;

                scores[inferred] = scores.GetValueOrDefault(inferred) + weight;
                sourceCounts[item.Source] = sourceCounts.GetValueOrDefault(item.Source) + 1;
            }
        }

        if (scores.Count == 0)
            return (EmailPattern.Unknown, "Default", 0);

        var bestPattern = scores.OrderByDescending(kv => kv.Value).First().Key;
        var topSource = sourceCounts.OrderByDescending(kv => kv.Value).First().Key;
        return (bestPattern, topSource, scores.Values.Sum());
    }

    private static EmailPattern InferPatternFromMatch(string? fullName, string email, string domain)
    {
        if (string.IsNullOrWhiteSpace(fullName) || string.IsNullOrWhiteSpace(email))
            return EmailPattern.Unknown;

        var emailLower = email.Trim().ToLowerInvariant();
        var (cleanName, _) = CleanCapturedPerson(fullName, null);
        foreach (var v in NormalizeNameVariants(cleanName))
        {
            foreach (var pat in PatternSearchOrder)
            {
                var candidate = FormatEmail(v.First, v.Last, domain, pat);
                if (string.Equals(candidate, emailLower, StringComparison.OrdinalIgnoreCase))
                    return pat;
            }
        }
        return EmailPattern.Unknown;
    }

    public static EmailPattern DetectCorporateEmailPattern(List<string> realEmails)
    {
        var evidence = realEmails.Select(e => (e, (string?)null, "Evidence")).ToList();
        var domain = realEmails.FirstOrDefault(e => e.Contains('@'))?.Split('@')[1];
        var (pat, _, count) = DetectPatternWithSource(evidence, domain);
        return count > 0 ? pat : EmailPattern.FirstDotLast;
    }

    public static List<string> GenerateEmailCandidates(string fullName, string domain, EmailPattern preferred)
    {
        var variants = NormalizeNameVariants(fullName);
        if (variants.Count == 0) return new List<string>();

        var first = variants[0].First;
        var last = variants[0].Last;
        var list = new List<string>();

        if (preferred != EmailPattern.Unknown)
        {
            var prefEmail = FormatEmail(first, last, domain, preferred);
            if (!string.IsNullOrWhiteSpace(prefEmail)) list.Add(prefEmail);
        }

        foreach (var pat in PatternSearchOrder)
        {
            var em = FormatEmail(first, last, domain, pat);
            if (!string.IsNullOrWhiteSpace(em)) list.Add(em);
        }

        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string FormatEmail(string first, string last, string domain, EmailPattern pattern)
    {
        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(last))
            return string.Empty;

        return pattern switch
        {
            EmailPattern.FirstDotLast => $"{first}.{last}@{domain}",
            EmailPattern.FirstDotLastInitial => $"{first}.{last[0]}@{domain}",
            _ => $"{first}.{last}@{domain}"
        };
    }

    private static string PatternToTemplate(EmailPattern pattern, string? domain)
    {
        var dom = string.IsNullOrWhiteSpace(domain) ? "company.com" : domain;
        return pattern switch
        {
            EmailPattern.FirstDotLast => $"first.last@{dom}",
            EmailPattern.FirstDotLastInitial => $"first.l@{dom}",
            _ => $"first.last@{dom}"
        };
    }

    private static EmailPattern ParsePatternTemplate(string? template)
    {
        var t = (template ?? "").Split('@')[0].ToLowerInvariant();
        return t switch
        {
            "first.l" or "first.initial" => EmailPattern.FirstDotLastInitial,
            _ => EmailPattern.FirstDotLast
        };
    }

    private static string FormatSmtpStatus(SmtpDomainStatus status) => status switch
    {
        SmtpDomainStatus.StrictReachable => "Verified",
        SmtpDomainStatus.CatchAll => "CatchAll",
        SmtpDomainStatus.Blocked => "Blocked",
        SmtpDomainStatus.NoMx => "NoMx",
        _ => "Unavailable"
    };

    private static List<(string First, string Last)> NormalizeNameVariants(string fullName)
    {
        var result = new List<(string First, string Last)>();
        if (string.IsNullOrWhiteSpace(fullName)) return result;

        // Strip common titles, pronouns, trailing credentials
        var s = Regex.Replace(fullName, @"\([^)]*\)", " ");
        s = Regex.Replace(s, @"\b(Dr|Mr|Mrs|Ms|Prof|Eng|Sir)\b\.?", " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @",\s*(MBA|PhD|PMP|CPA|CISSP|MD|Jr|Sr|II|III|IV)\b.*$", "", RegexOptions.IgnoreCase);

        // Handle "Last, First" format when cleanly comma-separated into two parts
        if (s.Contains(','))
        {
            var commaParts = s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (commaParts.Length == 2 && commaParts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 2)
                s = $"{commaParts[1]} {commaParts[0]}";
        }

        // Transliterate diacritics (José -> Jose) before keeping ASCII letters
        var formD = s.Normalize(NormalizationForm.FormD);
        var asciiSb = new StringBuilder(formD.Length);
        foreach (var ch in formD)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                asciiSb.Append(ch);
        }

        var tokens = Regex.Replace(asciiSb.ToString().ToLowerInvariant(), @"[^a-z\s]", " ")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 1)
            .ToArray();

        if (tokens.Length == 0) return result;
        if (tokens.Length == 1)
        {
            result.Add((tokens[0], ""));
            return result;
        }

        // Primary: First + Last
        result.Add((tokens[0], tokens[^1]));

        // Alternate splits when middle name/initial exists (e.g. "Sai Kiran Reddy")
        if (tokens.Length >= 3)
        {
            result.Add((tokens[0], tokens[1]));
            result.Add((tokens[1], tokens[^1]));
            result.Add((tokens[0] + tokens[1], tokens[^1]));
        }

        // Fallback reversed order
        if (tokens[0] != tokens[^1])
            result.Add((tokens[^1], tokens[0]));

        return result.Distinct().ToList();
    }

    private static string NormalizeLookupName(string? name)
    {
        var (cn, _) = CleanCapturedPerson(name ?? "", null);
        return Regex.Replace(cn.ToLowerInvariant(), @"\s+", " ").Trim();
    }

    private static (string Name, string Role) CleanCapturedPerson(string rawName, string? rawHeadline)
    {
        var firstLine = (rawName ?? string.Empty)
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? string.Empty;
        var cleaned = Regex.Replace(firstLine, @"\s*\|\s*LinkedIn.*$", "", RegexOptions.IgnoreCase).Trim();
        cleaned = Regex.Replace(cleaned, @"\s*-\s*LinkedIn.*$", "", RegexOptions.IgnoreCase).Trim();
        cleaned = Regex.Replace(cleaned, @"\s*[•·]\s*(?:1st|2nd|3rd\+?)\b.*$", "", RegexOptions.IgnoreCase).Trim();

        var segments = cleaned.Split(new[] { " - ", " – ", " | " }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var name = segments.Length > 0 ? segments[0] : cleaned;
        var roleFromTitle = segments.Length > 1 ? string.Join(" · ", segments.Skip(1)) : string.Empty;
        var role = !string.IsNullOrWhiteSpace(rawHeadline) ? rawHeadline.Trim() : roleFromTitle;
        if (role.Length > 90) role = role[..90] + "...";

        return (name, role);
    }

    private async Task<List<DiscoveredContactDto>> ScrapeCompanyPublicPagesAsync(string companyName, string domain, string? jobTitle, CancellationToken ct)
    {
        var results = new List<DiscoveredContactDto>();
        var paths = new[] { "", "/about", "/team", "/leadership", "/careers", "/contact", "/people" };

        var pageTasks = paths.Select(async p =>
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"https://{domain}{p}");
                req.Headers.UserAgent.ParseAdd("ReferFlow/1.0");
                using var resp = await _http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) return string.Empty;
                return await resp.Content.ReadAsStringAsync(ct);
            }
            catch { return string.Empty; }
        });

        var pages = await Task.WhenAll(pageTasks);
        var combinedHtml = string.Join("\n", pages);
        if (string.IsNullOrWhiteSpace(combinedHtml)) return results;

        var emailPattern = $@"\b[a-zA-Z0-9._%+-]+@{Regex.Escape(domain)}\b";
        foreach (Match m in Regex.Matches(combinedHtml, emailPattern, RegexOptions.IgnoreCase))
        {
            var email = m.Value.Trim().ToLowerInvariant();
            var local = email.Split('@')[0];
            if (GenericEmailPrefixes.Contains(local) &&
                !(local.Contains("career") || local.Contains("job") || local.Contains("talent") || local.Contains("recruit") || local.Contains("hr")))
            {
                continue;
            }

            var isHr = local.Contains("career") || local.Contains("job") || local.Contains("talent") || local.Contains("recruit") || local.Contains("hr") || local.Contains("people");
            var role = isHr ? "Talent / Recruiting Team" : "Company Contact";
            var name = isHr ? $"{companyName} Recruiting ({local})" : InferNameFromEmail(email);

            results.Add(new DiscoveredContactDto(
                name, email, role, isHr ? "HR / Recruiter" : CategorizeRole(role, jobTitle),
                companyName, $"Website ({domain})", "Public Email", null, false, new List<string>()));
        }

        foreach (Match m in Regex.Matches(combinedHtml, @"<script[^>]*type=[""']application/ld\+json[""'][^>]*>(.*?)</script>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
        {
            try
            {
                using var doc = JsonDocument.Parse(m.Groups[1].Value);
                ExtractJsonLdPeople(doc.RootElement, companyName, domain, jobTitle, results);
            }
            catch { /* Ignore malformed JSON-LD */ }
        }

        return results;
    }

    private static void ExtractJsonLdPeople(JsonElement el, string companyName, string domain, string? jobTitle, List<DiscoveredContactDto> results)
    {
        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
                ExtractJsonLdPeople(item, companyName, domain, jobTitle, results);
            return;
        }
        if (el.ValueKind != JsonValueKind.Object) return;

        if (el.TryGetProperty("@type", out var tEl) && tEl.GetString() == "Person" &&
            el.TryGetProperty("name", out var nEl) && nEl.GetString() is { Length: > 2 } name)
        {
            var role = el.TryGetProperty("jobTitle", out var jtEl) ? jtEl.GetString() ?? "Team Member" : "Team Member";
            var email = el.TryGetProperty("email", out var emEl) ? emEl.GetString()?.Replace("mailto:", "") : null;
            var candidates = GenerateEmailCandidates(name, domain, EmailPattern.FirstDotLast);
            var primary = !string.IsNullOrWhiteSpace(email) ? email : candidates.FirstOrDefault() ?? "";
            if (!string.IsNullOrWhiteSpace(primary))
            {
                results.Add(new DiscoveredContactDto(
                    name, primary, role, CategorizeRole(role, jobTitle),
                    companyName, $"Website ({domain})",
                    string.IsNullOrWhiteSpace(email) ? "MX Pattern Suggestion" : "Public Email",
                    null, string.IsNullOrWhiteSpace(email),
                    string.IsNullOrWhiteSpace(email) ? candidates.Skip(1).ToList() : new List<string>()));
            }
        }

        foreach (var prop in el.EnumerateObject())
        {
            if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                ExtractJsonLdPeople(prop.Value, companyName, domain, jobTitle, results);
        }
    }

    private async Task<List<DiscoveredContactDto>> FetchGitHubOrgPeopleAsync(string companyName, string? domain, string? jobTitle, bool hasMx, CancellationToken ct)
    {
        var list = new List<DiscoveredContactDto>();
        try
        {
            var slug = new string(companyName.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
            if (string.IsNullOrWhiteSpace(slug)) return list;

            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/orgs/{Uri.EscapeDataString(slug)}/public_members?per_page=18");
            req.Headers.UserAgent.ParseAdd("ReferFlow/1.0");
            using var resp = await _http.SendAsync(req, ct);

            var logins = new List<string>();
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                foreach (var u in doc.RootElement.EnumerateArray().Take(15))
                {
                    if (u.TryGetProperty("login", out var lEl) && lEl.GetString() is { } login)
                        logins.Add(login);
                }
            }
            else
            {
                using var sReq = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/search/users?q={Uri.EscapeDataString(companyName)}+type:user&per_page=10");
                sReq.Headers.UserAgent.ParseAdd("ReferFlow/1.0");
                using var sResp = await _http.SendAsync(sReq, ct);
                if (sResp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await sResp.Content.ReadAsStringAsync(ct));
                    if (doc.RootElement.TryGetProperty("items", out var items))
                    {
                        foreach (var u in items.EnumerateArray().Take(10))
                            if (u.TryGetProperty("login", out var lEl) && lEl.GetString() is { } login) logins.Add(login);
                    }
                }
            }

            var profileTasks = logins.Take(12).Select(async login =>
            {
                try
                {
                    using var uReq = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/users/{Uri.EscapeDataString(login)}");
                    uReq.Headers.UserAgent.ParseAdd("ReferFlow/1.0");
                    using var uResp = await _http.SendAsync(uReq, ct);
                    if (!uResp.IsSuccessStatusCode) return null;

                    using var uDoc = JsonDocument.Parse(await uResp.Content.ReadAsStringAsync(ct));
                    var root = uDoc.RootElement;
                    var name = root.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(name) || !name.Contains(' ')) return null;

                    var bio = root.TryGetProperty("bio", out var bEl) ? bEl.GetString() : null;
                    var publicEmail = root.TryGetProperty("email", out var eEl) ? eEl.GetString() : null;
                    var ghCompany = root.TryGetProperty("company", out var cEl) ? cEl.GetString() : null;
                    var htmlUrl = root.TryGetProperty("html_url", out var hEl) ? hEl.GetString() : null;

                    if (!resp.IsSuccessStatusCode && (ghCompany is null || !ghCompany.Contains(companyName, StringComparison.OrdinalIgnoreCase)))
                        return null;

                    var role = !string.IsNullOrWhiteSpace(bio) ? (bio.Length > 70 ? bio[..70] : bio) : "Software Engineer";
                    var hasRealEmail = !string.IsNullOrWhiteSpace(publicEmail);

                    var candidates = !string.IsNullOrWhiteSpace(domain)
                        ? GenerateEmailCandidates(name, domain, EmailPattern.FirstDotLast)
                        : new List<string>();

                    var email = hasRealEmail ? publicEmail! : candidates.FirstOrDefault() ?? "";
                    if (string.IsNullOrWhiteSpace(email)) return null;

                    return new DiscoveredContactDto(
                        name.Trim(),
                        email,
                        role,
                        CategorizeRole(role, jobTitle),
                        companyName,
                        "GitHub Public Org",
                        hasRealEmail ? "Public Email" : (hasMx ? "MX Pattern Suggestion" : "Unverified Pattern"),
                        htmlUrl,
                        !hasRealEmail,
                        hasRealEmail ? new List<string>() : candidates.Skip(1).ToList());
                }
                catch { return null; }
            });

            var profiles = await Task.WhenAll(profileTasks);
            list.AddRange(profiles.Where(p => p is not null)!);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GitHub org member discovery failed for {Company}", companyName);
        }
        return list;
    }

    private async Task<List<DiscoveredContactDto>> FetchGooglePublicPeopleAsync(string companyName, string? domain, string? jobTitle, bool hasMx, CancellationToken ct)
    {
        var list = new List<DiscoveredContactDto>();
        try
        {
            var apiKey = _config["JobSearch:GoogleApiKey"]!;
            var cseId = _config["JobSearch:GoogleCseId"]!;
            var queries = new[]
            {
                $"site:linkedin.com/in \"{companyName}\" (\"Engineering Manager\" OR \"Hiring Manager\" OR \"Director\" OR \"VP\")",
                $"site:linkedin.com/in \"{companyName}\" (\"Recruiter\" OR \"Talent Acquisition\" OR \"HR\")",
                $"site:linkedin.com/in \"{companyName}\" \"{jobTitle ?? "Software Engineer"}\""
            };

            foreach (var q in queries)
            {
                var url = $"https://www.googleapis.com/customsearch/v1?key={Uri.EscapeDataString(apiKey)}&cx={Uri.EscapeDataString(cseId)}&q={Uri.EscapeDataString(q)}&num=7";
                using var resp = await _http.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode) continue;

                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (!doc.RootElement.TryGetProperty("items", out var items)) continue;

                foreach (var item in items.EnumerateArray())
                {
                    var rawTitle = item.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
                    var link = item.TryGetProperty("link", out var lEl) ? lEl.GetString() : null;
                    var parts = rawTitle.Split(new[] { " - ", " | " }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 0) continue;

                    var name = parts[0].Trim();
                    if (!name.Contains(' ')) continue;
                    var role = parts.Length > 1 ? parts[1].Trim() : "Employee";

                    var candidates = !string.IsNullOrWhiteSpace(domain)
                        ? GenerateEmailCandidates(name, domain, EmailPattern.FirstDotLast)
                        : new List<string>();
                    if (candidates.Count == 0) continue;

                    list.Add(new DiscoveredContactDto(
                        name, candidates[0], role, CategorizeRole(role, jobTitle),
                        companyName, "Google LinkedIn Index",
                        hasMx ? "MX Pattern Suggestion" : "Unverified Pattern",
                        link, true, candidates.Skip(1).ToList()));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Google CSE employee discovery failed for {Company}", companyName);
        }
        return list;
    }

    private async Task<string?> ProbeCompanyDomainAsync(string companyName, CancellationToken ct)
    {
        var slug = new string(companyName.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        if (string.IsNullOrWhiteSpace(slug)) return null;

        foreach (var candidate in new[] { $"{slug}.com", $"{slug}.io", $"{slug}.ai", $"{slug}.dev", $"{slug}.co" })
        {
            var mx = await _verifier.GetMxHostsAsync(candidate, ct);
            if (mx.Count > 0)
                return candidate;
        }
        return $"{slug}.com";
    }

    public static async Task<bool> HasDnsMxRecordsAsync(string domain, CancellationToken ct = default)
    {
        using var http = new HttpClient();
        var verifier = new DnsSmtpMailboxVerifier(http);
        var mx = await verifier.GetMxHostsAsync(domain, ct);
        return mx.Count > 0;
    }

    private static string CategorizeRole(string role, string? targetJobTitle)
    {
        var r = role.ToLowerInvariant();
        if (r.Contains("recruit") || r.Contains("talent") || r.Contains("hr") || r.Contains("people") || r.Contains("sourcer"))
            return "HR / Recruiter";
        if (r.Contains("manager") || r.Contains("director") || r.Contains("vp") || r.Contains("head") || r.Contains("lead") || r.Contains("chief") || r.Contains("cto"))
            return "Manager";
        if (!string.IsNullOrWhiteSpace(targetJobTitle))
        {
            var titleTokens = targetJobTitle.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => t.Length > 3);
            if (titleTokens.Any(t => r.Contains(t))) return "Same Role";
        }
        return "Same Role";
    }

    private static string? ExtractCompanyDomainFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return null;
        var host = uri.Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase)
            .Replace("careers.", "", StringComparison.OrdinalIgnoreCase)
            .Replace("jobs.", "", StringComparison.OrdinalIgnoreCase);
        return AggregatorDomains.Any(a => host.EndsWith(a, StringComparison.OrdinalIgnoreCase)) ? null : host;
    }

    private static string? CleanDomain(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim().TrimStart('@').ToLowerInvariant().Replace("https://", "").Replace("http://", "").TrimEnd('/');
        s = s.Split('/')[0];
        if (s.StartsWith("www.")) s = s[4..];
        return s.Contains('.') ? s : null;
    }

    private static bool IsGenericMailbox(string email)
    {
        var local = email.Split('@')[0];
        return GenericEmailPrefixes.Contains(local);
    }

    private static string InferNameFromEmail(string email)
    {
        var local = email.Split('@')[0];
        return string.Join(' ', local.Split('.', '_', '-').Where(p => p.Length > 0).Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
    }
}
