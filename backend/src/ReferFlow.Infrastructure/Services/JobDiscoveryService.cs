using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Domain.Enums;

namespace ReferFlow.Infrastructure.Services;

public class JobDiscoveryService : IJobDiscoveryService
{
    private readonly HttpClient _http;
    private readonly IConfiguration _config;
    private readonly IAiProviderClient _ai;
    private readonly ILogger<JobDiscoveryService> _logger;

    public JobDiscoveryService(HttpClient http, IConfiguration config, IAiProviderClient ai, ILogger<JobDiscoveryService> logger)
    {
        _http = http;
        _config = config;
        _ai = ai;
        _http.Timeout = TimeSpan.FromSeconds(10);
        _logger = logger;
    }

    public static SocketsHttpHandler CreateIpv4PreferredHandler() => new()
    {
        ConnectCallback = async (ctx, ct) =>
        {
            var entry = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, AddressFamily.InterNetwork, ct);
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            try
            {
                await socket.ConnectAsync(entry, ctx.DnsEndPoint.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    };

    public async Task<DiscoverJobsResponse> SearchWebJobsAsync(DiscoverJobsQuery query, AiClientOptions? aiOptions = null, CancellationToken ct = default)
    {
        var searchTerms = (query.Query ?? string.Empty).Trim();
        var limit = Math.Clamp(query.Limit, 5, 80);
        var portalFilter = query.Portal?.Trim();

        var effectiveAi = aiOptions ?? BuildGlobalAiOptions();
        var hasAiSearch = effectiveAi is not null && !string.IsNullOrWhiteSpace(effectiveAi.ApiKey) && effectiveAi.EnableWebJobSearch;
        var hasGoogleCse = !string.IsNullOrWhiteSpace(_config["JobSearch:GoogleApiKey"]) &&
                           !string.IsNullOrWhiteSpace(_config["JobSearch:GoogleCseId"]);
        var hasRapidApi = !string.IsNullOrWhiteSpace(_config["JobSearch:RapidApiKey"]);
        var hasAdzuna = !string.IsNullOrWhiteSpace(_config["JobSearch:AdzunaAppId"]) &&
                        !string.IsNullOrWhiteSpace(_config["JobSearch:AdzunaAppKey"]);

        var activeSources = new List<string> { "Remotive", "Himalayas", "RemoteOK", "Arbeitnow", "Jobicy" };
        if (hasAiSearch) activeSources.Add($"AI Search ({effectiveAi!.Provider})");
        if (hasGoogleCse) activeSources.Add("Google Search");
        if (hasRapidApi) activeSources.Add("JSearch (LinkedIn/Indeed/Naukri)");
        if (hasAdzuna) activeSources.Add("Adzuna");

        var taskList = new List<Task<List<DiscoveredJobDto>>>
        {
            FetchRemotiveAsync(searchTerms, ct),
            FetchHimalayasAsync(ct),
            FetchRemoteOkAsync(ct),
            FetchJobicyAsync(searchTerms, ct),
            FetchArbeitnowAsync(ct)
        };

        if (hasAiSearch && !string.IsNullOrWhiteSpace(searchTerms))
            taskList.Add(_ai.SearchJobsWithAiAsync(query, effectiveAi!, ct));

        if (hasGoogleCse && !string.IsNullOrWhiteSpace(searchTerms))
            taskList.Add(FetchGoogleCustomSearchAsync(searchTerms, query.Location, query.Portal, ct));

        if (hasRapidApi)
            taskList.Add(FetchJSearchAsync(searchTerms, query.Location, query.RemoteOnly, ct));

        if (hasAdzuna)
            taskList.Add(FetchAdzunaAsync(searchTerms, query.Location, ct));

        var batches = await Task.WhenAll(taskList);
        var all = batches.SelectMany(b => b).ToList();

        var tokens = searchTerms
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => t.Length >= 2)
            .ToArray();

        IEnumerable<DiscoveredJobDto> filtered = all;

        if (tokens.Length > 0)
        {
            filtered = filtered.Where(j =>
            {
                var haystack = $"{j.Title} {j.CompanyName} {string.Join(' ', j.Tags)} {j.Location} {j.Description}";
                var hits = tokens.Count(t => haystack.Contains(t, StringComparison.OrdinalIgnoreCase));
                return tokens.Length <= 2 ? hits == tokens.Length : hits >= Math.Max(2, tokens.Length - 1);
            });
        }

        if (!string.IsNullOrWhiteSpace(query.Location))
        {
            var loc = query.Location.Trim();
            filtered = filtered.Where(j =>
                (j.Location?.Contains(loc, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (loc.Contains("remote", StringComparison.OrdinalIgnoreCase) && j.WorkMode == WorkMode.Remote));
        }

        if (!string.IsNullOrWhiteSpace(portalFilter))
        {
            filtered = filtered.Where(j => j.Source.Contains(portalFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (query.RemoteOnly)
        {
            filtered = filtered.Where(j => j.WorkMode == WorkMode.Remote);
        }

        var results = filtered
            .DistinctBy(j => j.JobUrl.Trim().ToLowerInvariant())
            .OrderByDescending(j => j.PublishedAt ?? DateTime.MinValue)
            .Take(limit)
            .ToList();

        return new DiscoverJobsResponse(results, activeSources, hasAiSearch || hasGoogleCse || hasRapidApi || hasAdzuna);
    }

    private AiClientOptions? BuildGlobalAiOptions()
    {
        var key = _config["AI:ApiKey"];
        if (string.IsNullOrWhiteSpace(key)) return null;
        var provider = _config["AI:Provider"] ?? "OpenAI";
        var model = _config["AI:Model"] ?? (provider.Equals("Gemini", StringComparison.OrdinalIgnoreCase) ? "gemini-2.0-flash" : "gpt-4o-mini");
        return new AiClientOptions(provider, key, model, _config["AI:BaseUrl"], true);
    }

    private static readonly Dictionary<string, string> PortalSiteOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        ["LinkedIn"] = "site:linkedin.com/jobs",
        ["Naukri"] = "site:naukri.com",
        ["Indeed"] = "site:indeed.com",
        ["Greenhouse"] = "site:boards.greenhouse.io",
        ["Lever"] = "site:jobs.lever.co",
        ["Ashby"] = "site:jobs.ashbyhq.com",
        ["Wellfound"] = "site:wellfound.com/jobs",
        ["Glassdoor"] = "site:glassdoor.com"
    };

    private static readonly HashSet<string> KnownLocationTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "remote", "hybrid", "onsite", "on-site", "wfh", "anywhere", "multiple locations", "pan india",
        "india", "usa", "us", "united states", "uk", "united kingdom", "canada", "germany", "singapore",
        "australia", "dubai", "uae", "europe", "apac", "emea",
        "bengaluru", "bangalore", "chennai", "hyderabad", "pune", "mumbai", "delhi", "new delhi",
        "noida", "gurgaon", "gurugram", "kolkata", "ahmedabad", "kochi", "coimbatore", "jaipur",
        "chandigarh", "trivandrum", "thiruvananthapuram", "indore", "nagpur", "surat", "vadodara",
        "new york", "san francisco", "seattle", "austin", "chicago", "boston", "los angeles",
        "london", "berlin", "amsterdam", "dublin", "toronto", "vancouver", "sydney", "melbourne",
        "karnataka", "tamil nadu", "telangana", "maharashtra", "haryana", "uttar pradesh"
    };

    public async Task<BuildGoogleJobQueryResponse> BuildGoogleJobQueryAsync(
        string userQuery,
        AiClientOptions? aiOptions = null,
        CancellationToken ct = default,
        List<string>? portals = null)
    {
        var raw = (userQuery ?? string.Empty).Trim();
        var cleanTerms = Regex.Replace(raw.Replace("\"", ""), @"\s+", " ").Trim();
        var effectiveAi = aiOptions ?? BuildGlobalAiOptions();

        var selectedSites = (portals ?? new List<string>())
            .Select(p => PortalSiteOperators.TryGetValue(p.Trim(), out var op) ? op : null)
            .Where(op => !string.IsNullOrWhiteSpace(op))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (selectedSites.Count == 0)
        {
            selectedSites = new List<string>
            {
                "site:linkedin.com/jobs", "site:naukri.com", "site:indeed.com",
                "site:boards.greenhouse.io", "site:jobs.lever.co", "site:jobs.ashbyhq.com"
            };
        }

        var siteClause = selectedSites.Count == 1
            ? selectedSites[0]!
            : $"({string.Join(" OR ", selectedSites)})";

        var fallbackQuery = string.IsNullOrWhiteSpace(cleanTerms)
            ? $"{siteClause} jobs"
            : $"{siteClause} {cleanTerms} jobs";
        var reframed = fallbackQuery;

        if (effectiveAi is not null && !string.IsNullOrWhiteSpace(effectiveAi.ApiKey) && !string.IsNullOrWhiteSpace(cleanTerms))
        {
            try
            {
                var systemPrompt = """
                    Convert the user's job search input into the simplest, highest-accuracy Google search query for recently posted job openings using ONLY the given site: operators.
                    Rules:
                    1. Output ONLY:
                    SUBJECT: query
                    BODY:
                    <single-line Google search query>
                    2. Do NOT wrap the query or trailing words in quotation marks (").
                    3. Keep the query concise (under 180 chars) and keep the exact site: operators provided.
                    """;
                var aiRes = await _ai.GenerateCompletionAsync(systemPrompt, $"Portals filter: {siteClause}\nUser search: {cleanTerms}", effectiveAi, ct);
                if (!aiRes.ModelUsed.StartsWith("template-fallback", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(aiRes.Body))
                {
                    var line = aiRes.Body.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
                    if (!string.IsNullOrWhiteSpace(line) && line.Length <= 220 && !line.Contains("```"))
                    {
                        line = Regex.Replace(line.Replace("\"", ""), @"\s+", " ").Trim();
                        if (!string.IsNullOrWhiteSpace(line))
                            reframed = line;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "AI query reframing fell back to deterministic query builder.");
            }
        }

        // Remove any stray double quotes cleanly
        reframed = Regex.Replace(reframed.Replace("\"", ""), @"\s+", " ").Trim();

        // tbs=qdr:w filters Google results to past week (latest / recently dropped jobs)
        var googleUrl = $"https://www.google.com/search?q={Uri.EscapeDataString(reframed)}&tbs=qdr:w";
        return new BuildGoogleJobQueryResponse(raw, reframed, googleUrl);
    }

    public List<DiscoveredJobDto> ProcessCapturedJobs(ImportCapturedJobsRequest request)
    {
        var list = new List<DiscoveredJobDto>();
        foreach (var item in request.Jobs.Take(40))
        {
            var rawTitle = (item.Title ?? string.Empty).Trim();
            var url = (item.JobUrl ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(rawTitle) || string.IsNullOrWhiteSpace(url) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                continue;

            var snippet = (item.Snippet ?? string.Empty).Trim();
            var source = !string.IsNullOrWhiteSpace(item.Source) ? item.Source.Trim() : InferPortalFromUrl(url);

            var (title, company, location) = ParseJobDetails(rawTitle, item.CompanyName, item.Location, snippet, url, source);
            var publishedAt = ParsePostedDate(item.PublishedAt, item.PostedText, snippet, rawTitle);

            var combined = $"{title} {snippet} {location}";
            var workMode = combined.Contains("remote", StringComparison.OrdinalIgnoreCase) ? WorkMode.Remote
                : combined.Contains("hybrid", StringComparison.OrdinalIgnoreCase) ? WorkMode.Hybrid
                : combined.Contains("onsite", StringComparison.OrdinalIgnoreCase) || combined.Contains("on-site", StringComparison.OrdinalIgnoreCase) ? WorkMode.Onsite
                : WorkMode.Unknown;

            list.Add(new DiscoveredJobDto(
                $"cap-{Math.Abs(url.GetHashCode())}",
                source,
                string.IsNullOrWhiteSpace(company) ? "Company unlisted" : company,
                title,
                url,
                string.IsNullOrWhiteSpace(snippet) ? title : snippet,
                new List<string>(),
                location,
                workMode,
                EmploymentType.FullTime,
                null,
                publishedAt));
        }

        return list
            .DistinctBy(j => j.JobUrl.ToLowerInvariant())
            .Take(30)
            .ToList();
    }

    private static (string Title, string Company, string? Location) ParseJobDetails(
        string rawTitle, string? explicitCompany, string? explicitLocation, string snippet, string url, string source)
    {
        string? location = !string.IsNullOrWhiteSpace(explicitLocation) ? explicitLocation.Trim() : null;
        string company = string.Empty;

        if (!string.IsNullOrWhiteSpace(explicitCompany))
        {
            var trimmed = explicitCompany.Trim();
            if (LooksLikeLocation(trimmed))
                location ??= trimmed;
            else if (!LooksLikeExperienceOrNoise(trimmed))
                company = trimmed;
        }

        // Strip trailing portal branding and date tags from Google/portal titles
        var cleaned = Regex.Replace(rawTitle, @"\s*(\||-|–|—)\s*(LinkedIn|Indeed\.com|Indeed|Naukri\.com|Naukri|Glassdoor|Greenhouse|Lever|Ashby|Wellfound|Google Jobs).*$", "", RegexOptions.IgnoreCase).Trim();
        cleaned = Regex.Replace(cleaned, @"\s*(\||-|–|·)\s*(\d+\+?\s*(?:min|hour|hr|day|week|month)s?\s+ago|Just posted|Today|Yesterday).*$", "", RegexOptions.IgnoreCase).Trim();

        string title = cleaned;

        // Pattern: "<Company> hiring <Role>"
        var hiringMatch = Regex.Match(cleaned, @"^(.+?)\s+(?:is\s+)?hiring\s+(.+)$", RegexOptions.IgnoreCase);
        if (hiringMatch.Success)
        {
            var left = hiringMatch.Groups[1].Value.Trim();
            var right = hiringMatch.Groups[2].Value.Trim();
            if (!LooksLikeLocation(left) && !LooksLikeExperienceOrNoise(left))
            {
                if (string.IsNullOrWhiteSpace(company)) company = left;
                title = right;
            }
        }
        else
        {
            // Pattern: "<Role> at <Company>" (avoiding "at Remote")
            var atMatch = Regex.Match(cleaned, @"^(.+?)\s+at\s+([^|–\-]+?)(?:\s+in\s+(.+))?$", RegexOptions.IgnoreCase);
            if (atMatch.Success)
            {
                title = atMatch.Groups[1].Value.Trim();
                var candidateComp = atMatch.Groups[2].Value.Trim();
                var candidateLoc = atMatch.Groups[3].Value.Trim();
                if (!LooksLikeLocation(candidateComp) && !LooksLikeExperienceOrNoise(candidateComp))
                {
                    if (string.IsNullOrWhiteSpace(company)) company = candidateComp;
                }
                else if (string.IsNullOrWhiteSpace(location))
                {
                    location = candidateComp;
                }
                if (!string.IsNullOrWhiteSpace(candidateLoc) && string.IsNullOrWhiteSpace(location))
                    location = candidateLoc;
            }
            else
            {
                // Multi-segment titles: e.g. "Backend Engineer - TCS - Bengaluru" or "Backend Engineer - Chennai, Tamil Nadu"
                var parts = cleaned.Split(new[] { " - ", " – ", " — ", " | ", " · " }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length >= 2)
                {
                    title = parts[0];
                    foreach (var seg in parts.Skip(1))
                    {
                        if (LooksLikeExperienceOrNoise(seg)) continue;
                        if (LooksLikeLocation(seg))
                        {
                            location ??= seg;
                        }
                        else if (string.IsNullOrWhiteSpace(company))
                        {
                            company = seg;
                        }
                    }
                }
            }
        }

        // Clean trailing " in <Location>" from title/company if present
        var inLoc = Regex.Match(title, @"\s+in\s+([A-Z][A-Za-z\s,./]+)$");
        if (inLoc.Success && LooksLikeLocation(inLoc.Groups[1].Value))
        {
            location ??= inLoc.Groups[1].Value.Trim();
            title = title[..inLoc.Index].Trim();
        }

        // If company is still missing (common for Indeed/Naukri Google snippets), inspect snippet text
        if (string.IsNullOrWhiteSpace(company) && !string.IsNullOrWhiteSpace(snippet))
        {
            company = ExtractCompanyFromSnippet(snippet, ref location);
        }

        // Fallback to ATS slug or non-aggregator career domain host
        if (string.IsNullOrWhiteSpace(company) && Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var segs = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if ((uri.Host.Contains("greenhouse.io") || uri.Host.Contains("lever.co") || uri.Host.Contains("ashbyhq.com")) && segs.Length > 0)
            {
                company = CultureText(segs[0]);
            }
            else if (InferPortalFromUrl(url) == "Google Search")
            {
                var host = uri.Host.Replace("www.", "", StringComparison.OrdinalIgnoreCase)
                    .Replace("careers.", "", StringComparison.OrdinalIgnoreCase)
                    .Replace("jobs.", "", StringComparison.OrdinalIgnoreCase);
                var brand = host.Split('.')[0];
                if (brand.Length >= 2) company = CultureText(brand);
            }
        }

        return (title, company, location);
    }

    private static string ExtractCompanyFromSnippet(string snippet, ref string? location)
    {
        // Common snippet forms: "Company: Acme Corp", "Apply for X at Acme Corp in Bengaluru", "Acme Corp · Bengaluru · 3 days ago"
        var labeled = Regex.Match(snippet, @"(?:Company|Employer|Organization)\s*:\s*([A-Z][A-Za-z0-9&.,' \-]{1,45}?)(?:\s*(?:\||·|•|,|;|\n)|$)");
        if (labeled.Success)
        {
            var c = labeled.Groups[1].Value.Trim();
            if (!LooksLikeLocation(c) && !LooksLikeExperienceOrNoise(c)) return c;
        }

        var metaHeader = Regex.Match(snippet, @"^(?:\d+\+?\s*(?:min|hour|hr|day|week|month)s?\s+ago\s*[—\-·|]+\s*)?([A-Z][A-Za-z0-9&.,' ]{1,40}?)\s*[·•]\s*([^·•\n]{2,40})");
        if (metaHeader.Success)
        {
            var first = metaHeader.Groups[1].Value.Trim();
            var second = metaHeader.Groups[2].Value.Trim();
            if (LooksLikeLocation(second) && string.IsNullOrWhiteSpace(location))
                location = second;
            if (!LooksLikeLocation(first) && !LooksLikeExperienceOrNoise(first) && !first.Contains("ago", StringComparison.OrdinalIgnoreCase))
                return first;
        }

        var atInSnippet = Regex.Match(snippet, @"\bat\s+([A-Z][A-Za-z0-9&.'\- ]{1,38}?)(?:\s+(?:in|is|are|for|on|,|\.|\||;)|$)");
        if (atInSnippet.Success)
        {
            var c = atInSnippet.Groups[1].Value.Trim();
            if (!LooksLikeLocation(c) && !LooksLikeExperienceOrNoise(c)) return c;
        }

        return string.Empty;
    }

    private static bool LooksLikeLocation(string text)
    {
        var t = text.Trim();
        if (string.IsNullOrWhiteSpace(t)) return false;
        if (KnownLocationTokens.Contains(t)) return true;

        // City, State/Country (e.g. "Bengaluru, Karnataka", "New York, NY", "Austin, TX")
        if (Regex.IsMatch(t, @"^[A-Za-z\s.]{2,28},\s*(?:[A-Z]{2}|[A-Za-z\s]{2,24})$"))
        {
            var suffix = t.Split(',')[^1].Trim();
            if (suffix.Length == 2 || KnownLocationTokens.Contains(suffix) || KnownLocationTokens.Contains(t.Split(',')[0].Trim()))
                return true;
        }

        // Slash or comma separated cities (e.g. "Bengaluru / Bangalore" or "Hyderabad, Chennai")
        var subParts = t.Split(new[] { '/', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (subParts.Length >= 1 && subParts.All(p => KnownLocationTokens.Contains(p) || p.Equals("Remote", StringComparison.OrdinalIgnoreCase)))
            return true;

        if (t.StartsWith("Remote", StringComparison.OrdinalIgnoreCase) && t.Length <= 30)
            return true;

        return false;
    }

    private static bool LooksLikeExperienceOrNoise(string text)
    {
        var t = text.Trim();
        if (Regex.IsMatch(t, @"^\d+\s*(?:[-to]+\s*\d+)?\+?\s*(?:yrs?|years?)\b", RegexOptions.IgnoreCase)) return true;
        if (Regex.IsMatch(t, @"^\d+\+?\s*(?:min|hour|hr|day|week|month)s?\s+ago$", RegexOptions.IgnoreCase)) return true;
        if (Regex.IsMatch(t, @"^(full[\s\-]?time|part[\s\-]?time|contract|internship|just posted|today|yesterday|fresher)$", RegexOptions.IgnoreCase)) return true;
        return false;
    }

    private static DateTime? ParsePostedDate(DateTime? explicitPublishedAt, string? postedText, string snippet, string title)
    {
        if (explicitPublishedAt.HasValue)
            return explicitPublishedAt.Value;

        var now = DateTime.UtcNow;
        var sources = new[] { postedText, snippet, title };

        foreach (var src in sources)
        {
            if (string.IsNullOrWhiteSpace(src)) continue;

            if (Regex.IsMatch(src, @"\b(just posted|active today|posted today|today)\b", RegexOptions.IgnoreCase))
                return now;

            if (Regex.IsMatch(src, @"\byesterday\b", RegexOptions.IgnoreCase))
                return now.AddDays(-1);

            var rel = Regex.Match(src, @"\b(\d+)\+?\s*(minute|min|hour|hr|day|week|month|year)s?\s+ago\b", RegexOptions.IgnoreCase);
            if (rel.Success && int.TryParse(rel.Groups[1].Value, out var amount))
            {
                var unit = rel.Groups[2].Value.ToLowerInvariant();
                return unit switch
                {
                    "minute" or "min" => now.AddMinutes(-amount),
                    "hour" or "hr" => now.AddHours(-amount),
                    "day" => now.AddDays(-amount),
                    "week" => now.AddDays(-amount * 7),
                    "month" => now.AddDays(-amount * 30),
                    "year" => now.AddDays(-amount * 365),
                    _ => null
                };
            }

            // Compact badge format seen on Naukri/LinkedIn cards: "3d ago", "Posted 2d", "2w"
            var compact = Regex.Match(src, @"(?:^|\s|·)(\d+)\s*(h|d|w|mo)(?:\s+ago)?(?:\s|$|·)", RegexOptions.IgnoreCase);
            if (compact.Success && int.TryParse(compact.Groups[1].Value, out var cAmt))
            {
                var cu = compact.Groups[2].Value.ToLowerInvariant();
                return cu switch
                {
                    "h" => now.AddHours(-cAmt),
                    "d" => now.AddDays(-cAmt),
                    "w" => now.AddDays(-cAmt * 7),
                    "mo" => now.AddDays(-cAmt * 30),
                    _ => null
                };
            }

            var abs = Regex.Match(src, @"\b((?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Sept|Oct|Nov|Dec)[a-z]*\.?\s+\d{1,2},?\s+\d{4}|\d{1,2}\s+(?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Sept|Oct|Nov|Dec)[a-z]*\.?\s+\d{4}|\d{4}-\d{2}-\d{2})\b", RegexOptions.IgnoreCase);
            if (abs.Success && DateTime.TryParse(abs.Groups[1].Value, out var parsedDt))
                return DateTime.SpecifyKind(parsedDt, DateTimeKind.Utc);
        }

        return null;
    }

    private static string CultureText(string raw)
        => string.IsNullOrWhiteSpace(raw) ? raw : char.ToUpperInvariant(raw[0]) + raw[1..];

    private static string InferPortalFromUrl(string url)
    {
        var u = url.ToLowerInvariant();
        if (u.Contains("linkedin.com")) return "LinkedIn";
        if (u.Contains("naukri.com")) return "Naukri";
        if (u.Contains("indeed.com")) return "Indeed";
        if (u.Contains("greenhouse.io")) return "Greenhouse";
        if (u.Contains("lever.co")) return "Lever";
        if (u.Contains("ashbyhq.com")) return "Ashby";
        if (u.Contains("glassdoor")) return "Glassdoor";
        return "Google Search";
    }

    private async Task<List<DiscoveredJobDto>> FetchGoogleCustomSearchAsync(string query, string? location, string? portal, CancellationToken ct)
    {
        try
        {
            var apiKey = _config["JobSearch:GoogleApiKey"]!;
            var cseId = _config["JobSearch:GoogleCseId"]!;
            var siteFilter = portal?.ToLowerInvariant() switch
            {
                "linkedin" => "site:linkedin.com/jobs",
                "naukri" => "site:naukri.com",
                "indeed" => "site:indeed.com",
                _ => "(site:linkedin.com/jobs OR site:naukri.com OR site:indeed.com OR site:boards.greenhouse.io OR site:jobs.lever.co)"
            };
            var q = $"{siteFilter} {query} {location}".Trim();
            var url = $"https://www.googleapis.com/customsearch/v1?key={Uri.EscapeDataString(apiKey)}&cx={Uri.EscapeDataString(cseId)}&q={Uri.EscapeDataString(q)}&num=10&dateRestrict=w2";

            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return new();

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("items", out var items)) return new();

            var list = new List<DiscoveredJobDto>();
            foreach (var el in items.EnumerateArray())
            {
                var title = el.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
                var link = el.TryGetProperty("link", out var lEl) ? lEl.GetString() ?? "" : "";
                var snippet = el.TryGetProperty("snippet", out var sEl) ? sEl.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(link)) continue;

                var source = link.Contains("linkedin.com", StringComparison.OrdinalIgnoreCase) ? "LinkedIn"
                    : link.Contains("naukri.com", StringComparison.OrdinalIgnoreCase) ? "Naukri"
                    : link.Contains("indeed.com", StringComparison.OrdinalIgnoreCase) ? "Indeed"
                    : "Google Search";

                list.Add(new DiscoveredJobDto(
                    $"gcse-{Math.Abs(link.GetHashCode())}", source, "Via Google Search",
                    title, link, snippet, new List<string>(), location, WorkMode.Unknown,
                    EmploymentType.FullTime, null, DateTime.UtcNow));
            }
            return list;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Google Custom Search failed");
            return new();
        }
    }

    private async Task<List<DiscoveredJobDto>> FetchRemotiveAsync(string query, CancellationToken ct)
    {
        try
        {
            var url = string.IsNullOrWhiteSpace(query)
                ? "https://remotive.com/api/remote-jobs?limit=30"
                : $"https://remotive.com/api/remote-jobs?search={Uri.EscapeDataString(query)}&limit=30";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("ReferFlow/1.0");
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return new();

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("jobs", out var jobs)) return new();

            var list = new List<DiscoveredJobDto>();
            foreach (var el in jobs.EnumerateArray())
            {
                var id = el.TryGetProperty("id", out var idEl) ? idEl.ToString() : Guid.NewGuid().ToString("N");
                var title = el.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
                var company = el.TryGetProperty("company_name", out var cEl) ? cEl.GetString()?.Trim() ?? "" : "";
                var jobUrl = el.TryGetProperty("url", out var uEl) ? uEl.GetString() ?? "" : "";
                var rawDesc = el.TryGetProperty("description", out var dEl) ? dEl.GetString() ?? "" : "";
                var loc = el.TryGetProperty("candidate_required_location", out var lEl) ? lEl.GetString() : "Remote";
                var salary = el.TryGetProperty("salary", out var sEl) ? sEl.GetString() : null;
                var jobType = el.TryGetProperty("job_type", out var jtEl) ? jtEl.GetString() : null;
                DateTime? pubDate = el.TryGetProperty("publication_date", out var pEl) && DateTime.TryParse(pEl.GetString(), out var dt)
                    ? DateTime.SpecifyKind(dt, DateTimeKind.Utc)
                    : null;

                var tags = new List<string>();
                if (el.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tg in tagsEl.EnumerateArray().Take(8))
                        if (tg.GetString() is { Length: > 0 } s) tags.Add(s);
                }

                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(jobUrl)) continue;

                list.Add(new DiscoveredJobDto(
                    $"remotive-{id}", "Remotive", company, title, jobUrl, StripHtml(rawDesc),
                    tags, loc, WorkMode.Remote, MapEmploymentType(jobType),
                    string.IsNullOrWhiteSpace(salary) ? null : salary, pubDate));
            }
            return list;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Remotive job search failed");
            return new();
        }
    }

    private async Task<List<DiscoveredJobDto>> FetchHimalayasAsync(CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://himalayas.app/jobs/api?limit=50");
            req.Headers.UserAgent.ParseAdd("ReferFlow/1.0");
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return new();

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("jobs", out var jobs)) return new();

            var list = new List<DiscoveredJobDto>();
            foreach (var el in jobs.EnumerateArray())
            {
                var title = el.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
                var company = el.TryGetProperty("companyName", out var cEl) ? cEl.GetString()?.Trim() ?? "" : "";
                var jobUrl = (el.TryGetProperty("applicationLink", out var alEl) ? alEl.GetString() : null)
                             ?? (el.TryGetProperty("guid", out var gEl) ? gEl.GetString() : null) ?? "";
                var rawDesc = el.TryGetProperty("description", out var dEl) ? dEl.GetString() ?? "" : "";
                var empType = el.TryGetProperty("employmentType", out var etEl) ? etEl.GetString() : null;

                string? loc = "Remote";
                if (el.TryGetProperty("locationRestrictions", out var lrEl) && lrEl.ValueKind == JsonValueKind.Array)
                {
                    var locs = lrEl.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
                    if (locs.Count > 0) loc = string.Join(", ", locs);
                }

                string? salaryRange = null;
                if (el.TryGetProperty("minSalary", out var minS) && minS.ValueKind == JsonValueKind.Number &&
                    el.TryGetProperty("maxSalary", out var maxS) && maxS.ValueKind == JsonValueKind.Number)
                {
                    var cur = el.TryGetProperty("currency", out var curEl) ? curEl.GetString() ?? "USD" : "USD";
                    salaryRange = $"{cur} {minS.GetDecimal():N0} - {maxS.GetDecimal():N0}";
                }

                DateTime? pubDate = el.TryGetProperty("pubDate", out var pEl) && pEl.TryGetInt64(out var unix)
                    ? DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime
                    : null;

                var tags = new List<string>();
                if (el.TryGetProperty("categories", out var catEl) && catEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tg in catEl.EnumerateArray().Take(5))
                        if (tg.GetString() is { Length: > 0 } s) tags.Add(s.Replace('-', ' '));
                }

                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(jobUrl)) continue;

                list.Add(new DiscoveredJobDto(
                    $"himalayas-{Math.Abs(jobUrl.GetHashCode())}", "Himalayas", company, title, jobUrl,
                    StripHtml(rawDesc), tags, loc, WorkMode.Remote, MapEmploymentType(empType),
                    salaryRange, pubDate));
            }
            return list;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Himalayas job search failed");
            return new();
        }
    }

    private async Task<List<DiscoveredJobDto>> FetchRemoteOkAsync(CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://remoteok.com/api");
            req.Headers.UserAgent.ParseAdd("ReferFlow/1.0");
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return new();

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return new();

            var list = new List<DiscoveredJobDto>();
            foreach (var el in doc.RootElement.EnumerateArray().Skip(1).Take(60))
            {
                var id = el.TryGetProperty("id", out var idEl) ? idEl.ToString() : "";
                var title = el.TryGetProperty("position", out var tEl) ? tEl.GetString() ?? "" : "";
                var company = el.TryGetProperty("company", out var cEl) ? cEl.GetString()?.Trim() ?? "" : "";
                var jobUrl = (el.TryGetProperty("apply_url", out var auEl) ? auEl.GetString() : null)
                             ?? (el.TryGetProperty("url", out var uEl) ? uEl.GetString() : null) ?? "";
                var rawDesc = el.TryGetProperty("description", out var dEl) ? dEl.GetString() ?? "" : "";
                var loc = el.TryGetProperty("location", out var lEl) ? lEl.GetString() : "Remote";

                DateTime? pubDate = el.TryGetProperty("date", out var dtEl) && DateTime.TryParse(dtEl.GetString(), out var dt)
                    ? dt.ToUniversalTime()
                    : null;

                string? salaryRange = null;
                if (el.TryGetProperty("salary_min", out var sMin) && sMin.TryGetInt32(out var minV) && minV > 0 &&
                    el.TryGetProperty("salary_max", out var sMax) && sMax.TryGetInt32(out var maxV) && maxV > 0)
                {
                    salaryRange = $"${minV:N0} - ${maxV:N0}";
                }

                var tags = new List<string>();
                if (el.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tg in tagsEl.EnumerateArray().Take(6))
                        if (tg.GetString() is { Length: > 0 } s) tags.Add(s);
                }

                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(jobUrl)) continue;

                list.Add(new DiscoveredJobDto(
                    $"remoteok-{id}", "RemoteOK", company, title, jobUrl, StripHtml(rawDesc),
                    tags, string.IsNullOrWhiteSpace(loc) ? "Remote" : loc,
                    WorkMode.Remote, EmploymentType.FullTime, salaryRange, pubDate));
            }
            return list;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "RemoteOK job search failed");
            return new();
        }
    }

    private async Task<List<DiscoveredJobDto>> FetchJobicyAsync(string query, CancellationToken ct)
    {
        try
        {
            var tag = query.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            var url = string.IsNullOrWhiteSpace(tag)
                ? "https://jobicy.com/api/v2/remote-jobs?count=25"
                : $"https://jobicy.com/api/v2/remote-jobs?count=25&tag={Uri.EscapeDataString(tag)}";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("ReferFlow/1.0");
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return new();

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("jobs", out var jobs)) return new();

            var list = new List<DiscoveredJobDto>();
            foreach (var el in jobs.EnumerateArray())
            {
                var id = el.TryGetProperty("id", out var idEl) ? idEl.ToString() : Guid.NewGuid().ToString("N");
                var title = el.TryGetProperty("jobTitle", out var tEl) ? WebUtility.HtmlDecode(tEl.GetString() ?? "") : "";
                var company = el.TryGetProperty("companyName", out var cEl) ? WebUtility.HtmlDecode(cEl.GetString() ?? "") : "";
                var jobUrl = el.TryGetProperty("url", out var uEl) ? uEl.GetString() ?? "" : "";
                var rawDesc = el.TryGetProperty("jobDescription", out var dEl) ? dEl.GetString() ?? "" : "";
                var loc = el.TryGetProperty("jobGeo", out var lEl) ? lEl.GetString() : "Remote";
                DateTime? pubDate = el.TryGetProperty("pubDate", out var pEl) && DateTime.TryParse(pEl.GetString(), out var dt)
                    ? dt.ToUniversalTime()
                    : null;

                var tags = new List<string>();
                if (el.TryGetProperty("jobIndustry", out var indEl) && indEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tg in indEl.EnumerateArray().Take(5))
                        if (tg.GetString() is { Length: > 0 } s) tags.Add(WebUtility.HtmlDecode(s));
                }

                string? jobType = null;
                if (el.TryGetProperty("jobType", out var jtEl) && jtEl.ValueKind == JsonValueKind.Array)
                    jobType = jtEl.EnumerateArray().FirstOrDefault().GetString();

                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(jobUrl)) continue;

                list.Add(new DiscoveredJobDto(
                    $"jobicy-{id}", "Jobicy", company, title, jobUrl, StripHtml(rawDesc),
                    tags, loc, WorkMode.Remote, MapEmploymentType(jobType), null, pubDate));
            }
            return list;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Jobicy job search failed");
            return new();
        }
    }

    private async Task<List<DiscoveredJobDto>> FetchArbeitnowAsync(CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://www.arbeitnow.com/api/job-board-api");
            req.Headers.UserAgent.ParseAdd("ReferFlow/1.0");
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return new();

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("data", out var data)) return new();

            var list = new List<DiscoveredJobDto>();
            foreach (var el in data.EnumerateArray().Take(100))
            {
                var slug = el.TryGetProperty("slug", out var idEl) ? idEl.GetString() ?? "" : "";
                var title = el.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
                var company = el.TryGetProperty("company_name", out var cEl) ? cEl.GetString() ?? "" : "";
                var jobUrl = el.TryGetProperty("url", out var uEl) ? uEl.GetString() ?? "" : "";
                var rawDesc = el.TryGetProperty("description", out var dEl) ? dEl.GetString() ?? "" : "";
                var loc = el.TryGetProperty("location", out var lEl) ? lEl.GetString() : null;
                var isRemote = el.TryGetProperty("remote", out var rEl) && rEl.ValueKind == JsonValueKind.True;
                DateTime? pubDate = el.TryGetProperty("created_at", out var cAt) && cAt.TryGetInt64(out var unix)
                    ? DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime
                    : null;

                var tags = new List<string>();
                if (el.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tg in tagsEl.EnumerateArray().Take(6))
                        if (tg.GetString() is { Length: > 0 } s) tags.Add(s);
                }

                string? jobType = null;
                if (el.TryGetProperty("job_types", out var jtEl) && jtEl.ValueKind == JsonValueKind.Array)
                    jobType = jtEl.EnumerateArray().FirstOrDefault().GetString();

                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(jobUrl)) continue;

                list.Add(new DiscoveredJobDto(
                    slug, "Arbeitnow", company, title, jobUrl, StripHtml(rawDesc),
                    tags, loc, isRemote ? WorkMode.Remote : WorkMode.Onsite, MapEmploymentType(jobType), null, pubDate));
            }
            return list;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Arbeitnow job search failed");
            return new();
        }
    }

    // Aggregates LinkedIn, Indeed, Naukri, Glassdoor, ZipRecruiter via JSearch (RapidAPI) when JobSearch:RapidApiKey is configured
    private async Task<List<DiscoveredJobDto>> FetchJSearchAsync(string query, string? location, bool remoteOnly, CancellationToken ct)
    {
        try
        {
            var apiKey = _config["JobSearch:RapidApiKey"]!;
            var fullQuery = string.IsNullOrWhiteSpace(location) ? query : $"{query} in {location}";
            var url = $"https://jsearch.p.rapidapi.com/search?query={Uri.EscapeDataString(fullQuery)}&page=1&num_pages=1&date_posted=week" +
                      (remoteOnly ? "&remote_jobs_only=true" : "");

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add("X-RapidAPI-Key", apiKey);
            req.Headers.Add("X-RapidAPI-Host", "jsearch.p.rapidapi.com");

            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return new();

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("data", out var data)) return new();

            var list = new List<DiscoveredJobDto>();
            foreach (var el in data.EnumerateArray())
            {
                var id = el.TryGetProperty("job_id", out var idEl) ? idEl.GetString() ?? "" : "";
                var publisher = el.TryGetProperty("job_publisher", out var pubEl) ? pubEl.GetString() ?? "JSearch" : "JSearch";
                var title = el.TryGetProperty("job_title", out var tEl) ? tEl.GetString() ?? "" : "";
                var company = el.TryGetProperty("employer_name", out var cEl) ? cEl.GetString() ?? "" : "";
                var jobUrl = el.TryGetProperty("job_apply_link", out var uEl) ? uEl.GetString() ?? "" : "";
                var desc = el.TryGetProperty("job_description", out var dEl) ? dEl.GetString() ?? "" : "";
                var city = el.TryGetProperty("job_city", out var ctEl) ? ctEl.GetString() : null;
                var country = el.TryGetProperty("job_country", out var coEl) ? coEl.GetString() : null;
                var isRemote = el.TryGetProperty("job_is_remote", out var rEl) && rEl.ValueKind == JsonValueKind.True;
                var empType = el.TryGetProperty("job_employment_type", out var etEl) ? etEl.GetString() : null;
                DateTime? pubDate = el.TryGetProperty("job_posted_at_timestamp", out var tsEl) && tsEl.TryGetInt64(out var unix)
                    ? DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime
                    : null;

                var loc = string.Join(", ", new[] { city, country }.Where(s => !string.IsNullOrWhiteSpace(s)));
                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(jobUrl)) continue;

                list.Add(new DiscoveredJobDto(
                    id, publisher, company, title, jobUrl, desc,
                    new List<string>(), string.IsNullOrWhiteSpace(loc) ? (isRemote ? "Remote" : null) : loc,
                    isRemote ? WorkMode.Remote : WorkMode.Onsite, MapEmploymentType(empType), null, pubDate));
            }
            return list;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "JSearch job search failed");
            return new();
        }
    }

    // Official Adzuna API (supports India 'in', US 'us', UK 'gb', etc.)
    private async Task<List<DiscoveredJobDto>> FetchAdzunaAsync(string query, string? location, CancellationToken ct)
    {
        try
        {
            var appId = _config["JobSearch:AdzunaAppId"]!;
            var appKey = _config["JobSearch:AdzunaAppKey"]!;
            var country = _config["JobSearch:AdzunaCountry"] ?? "in";

            var url = $"https://api.adzuna.com/v1/api/jobs/{Uri.EscapeDataString(country)}/search/1" +
                      $"?app_id={Uri.EscapeDataString(appId)}&app_key={Uri.EscapeDataString(appKey)}" +
                      $"&results_per_page=20&what={Uri.EscapeDataString(query)}&sort_by=date" +
                      (string.IsNullOrWhiteSpace(location) ? "" : $"&where={Uri.EscapeDataString(location)}");

            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return new();

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("results", out var results)) return new();

            var list = new List<DiscoveredJobDto>();
            foreach (var el in results.EnumerateArray())
            {
                var id = el.TryGetProperty("id", out var idEl) ? idEl.ToString() : "";
                var title = el.TryGetProperty("title", out var tEl) ? StripHtml(tEl.GetString() ?? "") : "";
                var company = el.TryGetProperty("company", out var coEl) && coEl.TryGetProperty("display_name", out var dn)
                    ? dn.GetString() ?? ""
                    : "";
                var jobUrl = el.TryGetProperty("redirect_url", out var uEl) ? uEl.GetString() ?? "" : "";
                var desc = el.TryGetProperty("description", out var dEl) ? StripHtml(dEl.GetString() ?? "") : "";
                var loc = el.TryGetProperty("location", out var lEl) && lEl.TryGetProperty("display_name", out var ln)
                    ? ln.GetString()
                    : null;
                DateTime? pubDate = el.TryGetProperty("created", out var pEl) && DateTime.TryParse(pEl.GetString(), out var dt)
                    ? dt.ToUniversalTime()
                    : null;

                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(jobUrl)) continue;

                list.Add(new DiscoveredJobDto(
                    $"adzuna-{id}", "Adzuna", company, title, jobUrl, desc,
                    new List<string>(), loc, WorkMode.Unknown, EmploymentType.FullTime, null, pubDate));
            }
            return list;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Adzuna job search failed");
            return new();
        }
    }

    private static string StripHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var text = Regex.Replace(html, "<(br|p|li|h[1-6]|div)[^>]*>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, "<[^>]+>", " ");
        text = WebUtility.HtmlDecode(text);
        text = Regex.Replace(text, @"[ \t]+", " ");
        text = Regex.Replace(text, @"\n{3,}", "\n\n").Trim();
        return text.Length > 4000 ? text[..4000] : text;
    }

    private static EmploymentType MapEmploymentType(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return EmploymentType.FullTime;
        if (raw.Contains("part", StringComparison.OrdinalIgnoreCase)) return EmploymentType.PartTime;
        if (raw.Contains("contract", StringComparison.OrdinalIgnoreCase)) return EmploymentType.Contract;
        if (raw.Contains("intern", StringComparison.OrdinalIgnoreCase)) return EmploymentType.Internship;
        if (raw.Contains("freelance", StringComparison.OrdinalIgnoreCase)) return EmploymentType.Freelance;
        return EmploymentType.FullTime;
    }
}
