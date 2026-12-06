using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using ReferFlow.Application.Interfaces;
using ReferFlow.Domain.Enums;

namespace ReferFlow.Infrastructure.Services;

public class JobExtractionService : IJobExtractionService
{
    private readonly HttpClient _http;
    private readonly ILogger<JobExtractionService> _logger;

    private static readonly string[] KnownSkills =
    {
        "C#", ".NET", "ASP.NET Core", "React", "TypeScript", "JavaScript", "PostgreSQL",
        "SQL", "Docker", "Kubernetes", "Azure", "AWS", "GCP", "Python", "Java", "Go",
        "GraphQL", "REST", "Redis", "Kafka", "Node.js", "Tailwind"
    };

    public JobExtractionService(HttpClient http, ILogger<JobExtractionService> logger)
    {
        _http = http;
        _http.Timeout = TimeSpan.FromSeconds(10);
        _logger = logger;
    }

    public async Task<JobExtractionResult> ExtractFromUrlAsync(string jobUrl, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(jobUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return Failed("Invalid URL format. Please enter a valid http(s) job URL.", jobUrl);
        }

        // Extract hints from URL path (company/jobId) even if site blocks automated scraping
        var hostCompany = InferCompanyFromHost(uri.Host);
        var urlJobId = InferJobIdFromUri(uri);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.UserAgent.ParseAdd("ReferFlowBot/1.0 (+https://referflow.local)");
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new JobExtractionResult(false, hostCompany, null, urlJobId, uri.Host, jobUrl, null,
                    new List<string>(), null, null, WorkMode.Unknown, EmploymentType.FullTime,
                    $"Target site returned HTTP {(int)resp.StatusCode}. Complete any missing details manually.");
            }

            var html = await resp.Content.ReadAsStringAsync(ct);

            // Try schema.org/JobPosting JSON-LD first
            var jsonLd = TryParseJsonLdJobPosting(html, jobUrl, hostCompany, urlJobId);
            if (jsonLd is not null) return jsonLd;

            // Fallback to OpenGraph / <title> metadata
            var title = ExtractMeta(html, "og:title") ?? ExtractHtmlTag(html, "title");
            var desc = ExtractMeta(html, "og:description") ?? ExtractMeta(html, "description");
            var company = ExtractMeta(html, "og:site_name") ?? hostCompany;

            title = WebUtility.HtmlDecode(title ?? string.Empty).Trim();
            desc = WebUtility.HtmlDecode(desc ?? string.Empty).Trim();
            var skills = KnownSkills.Where(s => desc.Contains(s, StringComparison.OrdinalIgnoreCase)).ToList();

            var ok = !string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(desc);
            return new JobExtractionResult(
                ok,
                company,
                string.IsNullOrWhiteSpace(title) ? null : title,
                urlJobId,
                uri.Host,
                jobUrl,
                string.IsNullOrWhiteSpace(desc) ? null : desc,
                skills,
                null,
                null,
                InferWorkMode(desc),
                EmploymentType.FullTime,
                ok ? "Job metadata extracted from page." : "Partial metadata extracted. Please complete missing fields manually.");
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Job URL extraction failed for {Url}", jobUrl);
            return new JobExtractionResult(false, hostCompany, null, urlJobId, uri.Host, jobUrl, null,
                new List<string>(), null, null, WorkMode.Unknown, EmploymentType.FullTime,
                "Could not fetch the remote job page (blocked or offline). Please fill in the details manually.");
        }
    }

    public async Task<JobExtractionResult> LookupByJobIdAsync(string jobId, string platform, string? careersUrl, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(careersUrl) && Uri.TryCreate(careersUrl, UriKind.Absolute, out var uri))
        {
            var candidateUrl = careersUrl.Contains(jobId, StringComparison.OrdinalIgnoreCase)
                ? careersUrl
                : $"{careersUrl.TrimEnd('/')}/{Uri.EscapeDataString(jobId)}";

            var urlResult = await ExtractFromUrlAsync(candidateUrl, ct);
            if (urlResult.Succeeded)
                return urlResult with { ExternalJobId = jobId, JobPlatform = platform };

            return urlResult with
            {
                ExternalJobId = jobId,
                JobPlatform = platform,
                Message = $"Could not auto-fetch Job ID '{jobId}' from {uri.Host}. Complete the remaining fields manually."
            };
        }

        return new JobExtractionResult(
            false, null, null, jobId, platform, null, null, new List<string>(),
            null, null, WorkMode.Unknown, EmploymentType.FullTime,
            $"No public API endpoint available for '{platform}' Job ID '{jobId}'. Enter a Careers URL or fill in the job details manually.");
    }

    private JobExtractionResult? TryParseJsonLdJobPosting(string html, string jobUrl, string? fallbackCompany, string? fallbackJobId)
    {
        var matches = Regex.Matches(html, @"<script[^>]*type=[""']application/ld\+json[""'][^>]*>(.*?)</script>",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);

        foreach (Match m in matches)
        {
            try
            {
                using var doc = JsonDocument.Parse(m.Groups[1].Value.Trim());
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Array)
                    root = root.EnumerateArray().FirstOrDefault(e => e.TryGetProperty("@type", out var t) && t.GetString()?.Contains("JobPosting") == true);

                if (root.ValueKind != JsonValueKind.Object) continue;
                if (!root.TryGetProperty("@type", out var typeEl) || !(typeEl.GetString()?.Contains("JobPosting") ?? false))
                    continue;

                var title = root.TryGetProperty("title", out var tEl) ? tEl.GetString() : null;
                var rawDesc = root.TryGetProperty("description", out var dEl) ? dEl.GetString() : null;
                var desc = WebUtility.HtmlDecode(Regex.Replace(rawDesc ?? string.Empty, "<[^>]+>", " ")).Trim();

                string? company = fallbackCompany;
                if (root.TryGetProperty("hiringOrganization", out var orgEl) && orgEl.TryGetProperty("name", out var orgName))
                    company = orgName.GetString() ?? company;

                string? location = null;
                if (root.TryGetProperty("jobLocation", out var locEl) && locEl.ValueKind == JsonValueKind.Object &&
                    locEl.TryGetProperty("address", out var addrEl) && addrEl.TryGetProperty("addressLocality", out var cityEl))
                    location = cityEl.GetString();

                var skills = KnownSkills.Where(s => desc.Contains(s, StringComparison.OrdinalIgnoreCase)).ToList();
                return new JobExtractionResult(
                    !string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(desc),
                    company, title, fallbackJobId, new Uri(jobUrl).Host, jobUrl, desc,
                    skills, null, location, InferWorkMode(desc + " " + location), EmploymentType.FullTime,
                    "Extracted structured JobPosting metadata.");
            }
            catch { /* Ignore malformed JSON-LD block */ }
        }
        return null;
    }

    private static string? ExtractMeta(string html, string propertyOrName)
    {
        var m = Regex.Match(html, $@"<meta[^>]+(?:property|name)=[""']{Regex.Escape(propertyOrName)}[""'][^>]+content=[""']([^""']*)[""']", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static string? ExtractHtmlTag(string html, string tag)
    {
        var m = Regex.Match(html, $@"<{tag}[^>]*>(.*?)</{tag}>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static string? InferCompanyFromHost(string host)
    {
        var parts = host.Replace("www.", "", StringComparison.OrdinalIgnoreCase)
            .Replace("careers.", "", StringComparison.OrdinalIgnoreCase)
            .Replace("jobs.", "", StringComparison.OrdinalIgnoreCase)
            .Split('.');
        if (parts.Length == 0 || string.IsNullOrWhiteSpace(parts[0])) return null;
        return char.ToUpperInvariant(parts[0][0]) + parts[0][1..];
    }

    private static string? InferJobIdFromUri(Uri uri)
    {
        var seg = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        return seg is not null && seg.Any(char.IsDigit) && seg.Length <= 40 ? seg : null;
    }

    private static WorkMode InferWorkMode(string text)
    {
        if (text.Contains("remote", StringComparison.OrdinalIgnoreCase)) return WorkMode.Remote;
        if (text.Contains("hybrid", StringComparison.OrdinalIgnoreCase)) return WorkMode.Hybrid;
        if (text.Contains("on-site", StringComparison.OrdinalIgnoreCase) || text.Contains("onsite", StringComparison.OrdinalIgnoreCase))
            return WorkMode.Onsite;
        return WorkMode.Unknown;
    }

    private static JobExtractionResult Failed(string msg, string? url) =>
        new(false, null, null, null, null, url, null, new List<string>(), null, null, WorkMode.Unknown, EmploymentType.FullTime, msg);
}
