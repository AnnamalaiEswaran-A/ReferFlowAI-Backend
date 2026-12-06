using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;
using ReferFlow.Domain.Enums;

namespace ReferFlow.Infrastructure.Services;

public class AiProviderClient : IAiProviderClient
{
    private readonly HttpClient _http;
    private readonly IConfiguration _config;
    private readonly ILogger<AiProviderClient> _logger;

    public AiProviderClient(HttpClient http, IConfiguration config, ILogger<AiProviderClient> logger)
    {
        _http = http;
        _config = config;
        _http.Timeout = TimeSpan.FromSeconds(25);
        _logger = logger;
    }

    public async Task<AiCompletionResult> GenerateCompletionAsync(
        string systemPrompt,
        string userPrompt,
        AiClientOptions? options = null,
        CancellationToken ct = default)
    {
        var provider = options?.Provider ?? _config["AI:Provider"] ?? "OpenAI";
        var apiKey = options?.ApiKey ?? _config["AI:ApiKey"];
        var model = options?.Model ?? _config["AI:Model"] ?? (provider.Equals("Gemini", StringComparison.OrdinalIgnoreCase) ? "gemini-2.0-flash" : "gpt-4o-mini");
        var baseUrl = options?.BaseUrl ?? _config["AI:BaseUrl"];

        if (string.IsNullOrWhiteSpace(apiKey))
            return new AiCompletionResult(string.Empty, string.Empty, "template-fallback-v1");

        try
        {
            if (provider.Equals("Gemini", StringComparison.OrdinalIgnoreCase))
            {
                return await CallGeminiTextAsync(apiKey, model, systemPrompt, userPrompt, ct);
            }

            var effectiveBase = provider.Equals("Perplexity", StringComparison.OrdinalIgnoreCase)
                ? "https://api.perplexity.ai"
                : (string.IsNullOrWhiteSpace(baseUrl) ? "https://api.openai.com/v1" : baseUrl.TrimEnd('/'));

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{effectiveBase}/chat/completions")
            {
                Content = JsonContent.Create(new
                {
                    model,
                    temperature = 0.4,
                    messages = new[]
                    {
                        new { role = "system", content = systemPrompt },
                        new { role = "user", content = userPrompt }
                    }
                })
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            var resp = await _http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var content = doc.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString() ?? string.Empty;

            var (subject, body) = ParseSubjectAndBody(content);
            return new AiCompletionResult(subject, body, model);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "External LLM request failed ({Provider}); using deterministic template fallback.", provider);
            return new AiCompletionResult(string.Empty, string.Empty, "template-fallback-v1");
        }
    }

    public async Task<List<DiscoveredJobDto>> SearchJobsWithAiAsync(DiscoverJobsQuery query, AiClientOptions options, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey) || !options.EnableWebJobSearch)
            return new();

        try
        {
            if (options.Provider.Equals("Gemini", StringComparison.OrdinalIgnoreCase))
                return await SearchWithGeminiGoogleGroundingAsync(query, options, ct);

            if (options.Provider.Equals("Perplexity", StringComparison.OrdinalIgnoreCase))
                return await SearchWithPerplexityAsync(query, options, ct);

            if (options.Provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase))
                return await SearchWithOpenAiWebAsync(query, options, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AI web job discovery failed for provider {Provider}", options.Provider);
        }

        return new();
    }

    private async Task<AiCompletionResult> CallGeminiTextAsync(string apiKey, string model, string systemPrompt, string userPrompt, CancellationToken ct)
    {
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(apiKey)}";
        using var resp = await _http.PostAsJsonAsync(url, new
        {
            systemInstruction = new { parts = new[] { new { text = systemPrompt } } },
            contents = new[] { new { role = "user", parts = new[] { new { text = userPrompt } } } },
            generationConfig = new { temperature = 0.4 }
        }, ct);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var text = doc.RootElement
            .GetProperty("candidates")[0]
            .GetProperty("content")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString() ?? string.Empty;

        var (subject, body) = ParseSubjectAndBody(text);
        return new AiCompletionResult(subject, body, model);
    }

    private async Task<List<DiscoveredJobDto>> SearchWithGeminiGoogleGroundingAsync(DiscoverJobsQuery query, AiClientOptions options, CancellationToken ct)
    {
        var portalHint = string.IsNullOrWhiteSpace(query.Portal)
            ? "LinkedIn, Naukri, Indeed, Glassdoor, Greenhouse, Lever, and company career pages"
            : query.Portal;
        var locHint = string.IsNullOrWhiteSpace(query.Location) ? "any location" : query.Location;
        var prompt = $$"""
            Search the web for recently posted / newly dropped job openings matching: "{{query.Query}}" in "{{locHint}}" (remoteOnly={{query.RemoteOnly}}) across {{portalHint}}.
            Return ONLY real job postings found in Google Search results. Do not invent URLs or companies.
            Respond strictly as a JSON array (no markdown fences) where each item has:
            {"title":"...","company":"...","source":"LinkedIn|Naukri|Indeed|Careers","url":"https://...","location":"...","description":"short summary"}
            """;

        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(options.Model)}:generateContent?key={Uri.EscapeDataString(options.ApiKey)}";
        using var resp = await _http.PostAsJsonAsync(url, new
        {
            contents = new[] { new { role = "user", parts = new[] { new { text = prompt } } } },
            tools = new object[] { new { google_search = new { } } }
        }, ct);

        if (!resp.IsSuccessStatusCode) return new();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var candidate = doc.RootElement.GetProperty("candidates")[0];

        var textParts = new List<string>();
        if (candidate.TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var parts))
        {
            foreach (var p in parts.EnumerateArray())
                if (p.TryGetProperty("text", out var t)) textParts.Add(t.GetString() ?? "");
        }
        var rawText = string.Join("\n", textParts);

        // Extract grounded chunks from Google Search Grounding as verified URLs
        var groundedChunks = new List<(string Url, string Title)>();
        if (candidate.TryGetProperty("groundingMetadata", out var gm) &&
            gm.TryGetProperty("groundingChunks", out var chunks))
        {
            foreach (var ch in chunks.EnumerateArray())
            {
                if (ch.TryGetProperty("web", out var web))
                {
                    var u = web.TryGetProperty("uri", out var uEl) ? uEl.GetString() : null;
                    var t = web.TryGetProperty("title", out var tEl) ? tEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(u))
                        groundedChunks.Add((u, t ?? "Job Listing"));
                }
            }
        }

        var parsed = ParseAiJobJsonArray(rawText, query.RemoteOnly);
        if (parsed.Count > 0) return parsed;

        // Fallback: surface grounded search chunk results directly when model didn't return strict JSON
        return groundedChunks.Take(15).Select((g, i) => new DiscoveredJobDto(
            $"gemini-ground-{i}-{Math.Abs(g.Url.GetHashCode())}",
            InferPortalFromUrlOrTitle(g.Url, g.Title),
            InferCompanyFromTitle(g.Title),
            g.Title,
            g.Url,
            $"Live Google Search grounded result for '{query.Query}'.",
            new List<string>(),
            query.Location,
            query.RemoteOnly ? WorkMode.Remote : WorkMode.Unknown,
            EmploymentType.FullTime,
            null,
            DateTime.UtcNow)).ToList();
    }

    private async Task<List<DiscoveredJobDto>> SearchWithPerplexityAsync(DiscoverJobsQuery query, AiClientOptions options, CancellationToken ct)
    {
        var prompt = $"Find 10 recently posted real job openings for '{query.Query}' {(string.IsNullOrWhiteSpace(query.Location) ? "" : $"in {query.Location}")} across LinkedIn, Naukri, Indeed, and company career boards. Return ONLY a JSON array: [{{\"title\":\"\",\"company\":\"\",\"source\":\"\",\"url\":\"\",\"location\":\"\",\"description\":\"\"}}]";
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.perplexity.ai/chat/completions")
        {
            Content = JsonContent.Create(new
            {
                model = string.IsNullOrWhiteSpace(options.Model) ? "sonar" : options.Model,
                messages = new[] { new { role = "user", content = prompt } }
            })
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return new();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var text = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
        return ParseAiJobJsonArray(text, query.RemoteOnly);
    }

    private async Task<List<DiscoveredJobDto>> SearchWithOpenAiWebAsync(DiscoverJobsQuery query, AiClientOptions options, CancellationToken ct)
    {
        var baseUrl = string.IsNullOrWhiteSpace(options.BaseUrl) ? "https://api.openai.com/v1" : options.BaseUrl.TrimEnd('/');
        var prompt = $"Use web search to find 10 recently posted real job openings for '{query.Query}' {(string.IsNullOrWhiteSpace(query.Location) ? "" : $"in {query.Location}")} across LinkedIn, Naukri, Indeed, and career pages. Return ONLY a JSON array: [{{\"title\":\"\",\"company\":\"\",\"source\":\"\",\"url\":\"\",\"location\":\"\",\"description\":\"\"}}]";
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/responses")
        {
            Content = JsonContent.Create(new
            {
                model = options.Model,
                tools = new object[] { new { type = "web_search_preview" } },
                input = prompt
            })
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return new();

        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var text = doc.RootElement.TryGetProperty("output_text", out var ot) ? ot.GetString() ?? "" : json;
        return ParseAiJobJsonArray(text, query.RemoteOnly);
    }

    private static List<DiscoveredJobDto> ParseAiJobJsonArray(string raw, bool remoteOnly)
    {
        try
        {
            var match = Regex.Match(raw, @"\[[\s\S]*\]");
            if (!match.Success) return new();
            using var doc = JsonDocument.Parse(match.Value);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return new();

            var list = new List<DiscoveredJobDto>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var title = el.TryGetProperty("title", out var t) ? t.GetString() : null;
                var company = el.TryGetProperty("company", out var c) ? c.GetString() : null;
                var url = el.TryGetProperty("url", out var u) ? u.GetString() : null;
                var source = el.TryGetProperty("source", out var s) ? s.GetString() : null;
                var loc = el.TryGetProperty("location", out var l) ? l.GetString() : null;
                var desc = el.TryGetProperty("description", out var d) ? d.GetString() : null;

                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(url) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    continue;

                list.Add(new DiscoveredJobDto(
                    $"ai-{Math.Abs(url.GetHashCode())}",
                    string.IsNullOrWhiteSpace(source) ? InferPortalFromUrlOrTitle(url, title) : source,
                    company ?? InferCompanyFromTitle(title),
                    title,
                    url,
                    desc ?? title,
                    new List<string>(),
                    loc,
                    remoteOnly || (loc?.Contains("remote", StringComparison.OrdinalIgnoreCase) ?? false) ? WorkMode.Remote : WorkMode.Unknown,
                    EmploymentType.FullTime,
                    null,
                    DateTime.UtcNow));
            }
            return list;
        }
        catch
        {
            return new();
        }
    }

    private static string InferPortalFromUrlOrTitle(string url, string title)
    {
        var combined = $"{url} {title}".ToLowerInvariant();
        if (combined.Contains("linkedin.com")) return "LinkedIn";
        if (combined.Contains("naukri.com")) return "Naukri";
        if (combined.Contains("indeed.com")) return "Indeed";
        if (combined.Contains("glassdoor")) return "Glassdoor";
        if (combined.Contains("greenhouse.io")) return "Greenhouse";
        if (combined.Contains("lever.co")) return "Lever";
        return "Google Web";
    }

    private static string InferCompanyFromTitle(string title)
    {
        var atIdx = title.IndexOf(" at ", StringComparison.OrdinalIgnoreCase);
        if (atIdx > 0 && atIdx + 4 < title.Length)
            return title[(atIdx + 4)..].Split('-', '|')[0].Trim();
        var parts = title.Split('-', '|');
        return parts.Length > 1 ? parts[^1].Trim() : "Company";
    }

    private static (string Subject, string Body) ParseSubjectAndBody(string content)
    {
        var subject = "Referral inquiry";
        var body = content.Trim();

        var lines = content.Replace("\r\n", "\n").Split('\n');
        var bodyLines = new List<string>();
        bool inBody = false;

        foreach (var line in lines)
        {
            if (!inBody && line.StartsWith("SUBJECT:", StringComparison.OrdinalIgnoreCase))
            {
                subject = line["SUBJECT:".Length..].Trim();
                continue;
            }
            if (!inBody && line.StartsWith("BODY:", StringComparison.OrdinalIgnoreCase))
            {
                inBody = true;
                var rest = line["BODY:".Length..].Trim();
                if (!string.IsNullOrWhiteSpace(rest)) bodyLines.Add(rest);
                continue;
            }
            bodyLines.Add(line);
        }

        if (bodyLines.Count > 0)
            body = string.Join("\n", bodyLines).Trim();

        return (subject, body);
    }
}
