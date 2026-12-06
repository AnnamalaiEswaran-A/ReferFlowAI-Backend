using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Configuration;
using ReferFlow.Application.DTOs;
using ReferFlow.Application.Interfaces;

namespace ReferFlow.Infrastructure.Services;

public class LocalFileStorageService : IFileStorageService
{
    private readonly string _rootPath;

    public LocalFileStorageService(IConfiguration config)
    {
        _rootPath = config["Storage:LocalPath"] ?? Path.Combine(AppContext.BaseDirectory, "storage");
        Directory.CreateDirectory(_rootPath);
    }

    public async Task<string> SaveFileAsync(Guid userId, string folder, string fileName, Stream content, string contentType, CancellationToken ct = default)
    {
        var relative = Path.Combine(userId.ToString("N"), folder, Path.GetFileName(fileName));
        var fullPath = Path.Combine(_rootPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        await using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
        await content.CopyToAsync(fs, ct);
        return relative.Replace('\\', '/');
    }

    public Task<Stream?> OpenReadAsync(string storagePath, CancellationToken ct = default)
    {
        var fullPath = Path.Combine(_rootPath, storagePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(fullPath))
            return Task.FromResult<Stream?>(null);
        Stream s = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Task.FromResult<Stream?>(s);
    }

    public Task DeleteFileAsync(string storagePath, CancellationToken ct = default)
    {
        var fullPath = Path.Combine(_rootPath, storagePath.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(fullPath)) File.Delete(fullPath);
        return Task.CompletedTask;
    }
}

public class ResumeParserService : IResumeParserService
{
    private static readonly string[] KnownSkills =
    {
        "C#", ".NET", "ASP.NET Core", "Entity Framework", "EF Core", "React", "TypeScript", "JavaScript",
        "Angular", "Vue.js", "Svelte", "Next.js", "Vite", "Node.js", "Express", "NestJS",
        "PostgreSQL", "MySQL", "SQL Server", "SQLite", "MongoDB", "SQL", "Redis", "Elasticsearch",
        "Docker", "Kubernetes", "Terraform", "Ansible", "Azure", "AWS", "GCP", "Python", "Django", "FastAPI",
        "Java", "Spring Boot", "Kotlin", "Go", "Rust", "C++", "PHP", "Laravel", "Ruby", "Rails",
        "Tailwind", "HTML", "CSS", "GraphQL", "REST", "gRPC", "Kafka", "RabbitMQ", "Microservices",
        "CI/CD", "GitHub Actions", "Jenkins", "Git", "Linux", "SignalR", "Hangfire",
        "Machine Learning", "PyTorch", "TensorFlow", "Spark", "Snowflake", "Databricks", "Power BI", "Tableau",
        "Playwright", "Cypress", "Selenium", "xUnit", "Jest", "Swift", "Flutter", "React Native"
    };

    private static readonly string[] RoleKeywords =
    {
        "software engineer", "senior engineer", "staff engineer", "principal engineer", "lead engineer",
        "backend engineer", "frontend engineer", "full stack", "full-stack", "fullstack",
        "software developer", "web developer", "mobile developer", "application developer",
        "devops engineer", "site reliability", "sre", "cloud engineer", "platform engineer",
        "data engineer", "data scientist", "machine learning engineer", "ml engineer", "ai engineer",
        "qa engineer", "test engineer", "sdet", "automation engineer",
        "engineering manager", "technical lead", "tech lead", "solution architect", "solutions architect",
        "software architect", "product manager", "program manager", "business analyst", "ui/ux designer"
    };

    public async Task<ParsedResumeResult> ParseAsync(Stream fileStream, string fileName, string contentType, CancellationToken ct = default)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        string text;

        using var ms = new MemoryStream();
        await fileStream.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();

        if (ext is ".txt" or ".md")
        {
            text = Encoding.UTF8.GetString(bytes);
        }
        else if (ext == ".docx")
        {
            text = ExtractDocxText(bytes);
        }
        else if (ext == ".pdf")
        {
            text = PdfTextExtractor.ExtractText(bytes);
        }
        else if (ext == ".doc")
        {
            text = ExtractLegacyDocText(bytes);
        }
        else
        {
            text = Encoding.UTF8.GetString(bytes);
        }

        text = NormalizePreserveLines(text);
        var skills = ExtractSkills(text);
        var suggestion = ExtractProfileSuggestion(text, skills);
        var summary = ExtractCleanSummary(text, fileName);

        return new ParsedResumeResult(text, skills, summary, suggestion);
    }

    private static string ExtractCleanSummary(string normalizedText, string fileName)
    {
        if (string.IsNullOrWhiteSpace(normalizedText))
            return $"Uploaded resume ({fileName}). No readable text could be extracted — if this PDF is a scanned image, please upload a text-based PDF or DOCX.";

        var lines = normalizedText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var summaryLines = new List<string>();
        var inSummarySection = false;

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            var headingKey = line.TrimEnd(':').Trim();
            if (Regex.IsMatch(headingKey, @"^(professional\s+summary|career\s+summary|executive\s+summary|summary|profile|objective|about\s+me)$", RegexOptions.IgnoreCase))
            {
                inSummarySection = true;
                continue;
            }

            if (inSummarySection)
            {
                if (Regex.IsMatch(headingKey, @"^(key\s+skills|technical\s+skills|skills|core\s+competencies|experience|work\s+experience|professional\s+experience|employment(\s+history)?|projects|education|certifications|achievements)$", RegexOptions.IgnoreCase) ||
                    (line.Length <= 40 && line == line.ToUpperInvariant() && line.Any(char.IsLetter) && !line.StartsWith('-') && !line.StartsWith('•')))
                {
                    break;
                }

                if (line.Length >= 20 && !line.Contains('@') && !line.Contains('|'))
                {
                    summaryLines.Add(line.TrimStart('•', '-', '*').Trim());
                    if (summaryLines.Sum(s => s.Length) >= 260 || summaryLines.Count >= 3) break;
                }
            }
        }

        // Fallback when resume has no explicit Summary heading: pick first clean prose lines skipping top contact headers
        if (summaryLines.Count == 0)
        {
            foreach (var raw in lines.Take(16))
            {
                var line = raw.Trim();
                if (line.Length < 35) continue;
                if (line.Contains('@') || line.Contains('|') || line.Contains("linkedin.com", StringComparison.OrdinalIgnoreCase) || line.Contains("github.com", StringComparison.OrdinalIgnoreCase)) continue;
                if (Regex.IsMatch(line, @"\+?\d[\d\s\-]{7,}")) continue;
                if (line == line.ToUpperInvariant() && line.Length <= 45) continue;
                summaryLines.Add(line.TrimStart('•', '-', '*').Trim());
                if (summaryLines.Sum(s => s.Length) >= 240 || summaryLines.Count >= 2) break;
            }
        }

        var combined = Regex.Replace(string.Join(" ", summaryLines), @"\s+", " ").Trim();
        if (string.IsNullOrWhiteSpace(combined))
            return string.Empty;

        if (combined.Length <= 280)
            return combined;

        var sentenceEnd = Regex.Matches(combined[..Math.Min(combined.Length, 281)], @"\.(?=\s|$)")
            .Cast<Match>()
            .Select(m => m.Index)
            .LastOrDefault(idx => idx >= 100);
        if (sentenceEnd > 0)
            return combined[..(sentenceEnd + 1)].Trim();

        var wordEnd = combined.LastIndexOf(' ', 275);
        return (wordEnd >= 80 ? combined[..wordEnd] : combined[..275]).TrimEnd(',', ';', ':', ' ') + "...";
    }

    public ParsedProfileSuggestion ExtractProfileSuggestion(string extractedText, IEnumerable<string>? existingSkills = null)
    {
        var normalized = NormalizePreserveLines(extractedText);
        var skills = existingSkills?.Any() == true
            ? existingSkills.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : ExtractSkills(normalized);

        if (string.IsNullOrWhiteSpace(normalized))
        {
            return new ParsedProfileSuggestion(null, null, null, null, null, null, skills, new(), new(), null, null);
        }

        var lines = normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var contactEmail = ExtractEmail(normalized);
        var linkedInUrl = ExtractLinkedInUrl(normalized);
        var portfolioUrl = ExtractPortfolioUrl(normalized, linkedInUrl);
        var fullName = ExtractFullName(lines, contactEmail);
        var (designation, company, headline) = ExtractRoleCompanyAndHeadline(lines, fullName, skills);
        var expYears = ExtractExperienceYears(normalized);
        var locations = ExtractLocations(lines);
        var preferredRoles = string.IsNullOrWhiteSpace(designation) ? new List<string>() : new List<string> { designation };

        return new ParsedProfileSuggestion(
            fullName,
            contactEmail,
            headline,
            designation,
            company,
            expYears,
            skills,
            preferredRoles,
            locations,
            linkedInUrl,
            portfolioUrl);
    }

    private static List<string> ExtractSkills(string text)
    {
        var matched = new List<string>();
        foreach (var skill in KnownSkills)
        {
            var escaped = Regex.Escape(skill);
            var rx = $@"(?<![A-Za-z0-9]){escaped}(?![A-Za-z0-9])";
            if (Regex.IsMatch(text, rx, RegexOptions.IgnoreCase))
                matched.Add(skill);
        }
        return matched.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string? ExtractEmail(string text)
    {
        foreach (Match m in Regex.Matches(text, @"\b([a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,24})\b"))
        {
            var em = m.Groups[1].Value.Trim();
            if (!em.StartsWith("noreply", StringComparison.OrdinalIgnoreCase))
                return em;
        }
        return null;
    }

    private static string? ExtractLinkedInUrl(string text)
    {
        var m = Regex.Match(text, @"(?:https?://)?(?:[a-z]{2,3}\.|www\.)?linkedin\.com/in/[a-zA-Z0-9\-_%]+/?", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        var url = m.Value.TrimEnd('/', '.', ',', ';');
        return url.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? url : $"https://{url}";
    }

    private static string? ExtractPortfolioUrl(string text, string? linkedInUrl)
    {
        foreach (Match m in Regex.Matches(text, @"(?:https?://(?:www\.)?[a-zA-Z0-9\-]+\.[a-zA-Z]{2,}(?:/[^\s,;)]*)?|(?:www\.|github\.com/)[a-zA-Z0-9\-._~:/?#[\]@!$&'()*+,;=%]+)", RegexOptions.IgnoreCase))
        {
            var url = m.Value.TrimEnd('.', ',', ';', ')');
            if (url.Contains("linkedin.com", StringComparison.OrdinalIgnoreCase)) continue;
            if (linkedInUrl is not null && url.Equals(linkedInUrl, StringComparison.OrdinalIgnoreCase)) continue;
            if (url.Contains("schemas.microsoft.com", StringComparison.OrdinalIgnoreCase) || url.Contains("w3.org", StringComparison.OrdinalIgnoreCase)) continue;
            return url.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? url : $"https://{url}";
        }
        return null;
    }

    private static string? ExtractFullName(string[] lines, string? email)
    {
        foreach (var rawLine in lines.Take(8))
        {
            var line = rawLine.Trim();
            if (line.Length < 4 || line.Length > 55) continue;
            if (line.Contains('@') || line.Contains("http", StringComparison.OrdinalIgnoreCase) || line.Contains("linkedin", StringComparison.OrdinalIgnoreCase)) continue;
            if (Regex.IsMatch(line, @"\d")) continue;
            if (Regex.IsMatch(line, @"\b(resume|curriculum vitae|cv|profile|summary|contact|experience|education|skills|portfolio|email|phone|mobile)\b", RegexOptions.IgnoreCase)) continue;

            // Strip trailing title separators if name is followed by "| Role"
            var candidate = line.Split(new[] { '|', '—', '–', '/' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0];
            var words = candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length is >= 2 and <= 4 && words.All(w => Regex.IsMatch(w, @"^[A-Za-z][A-Za-z.'\-]*$")))
            {
                return candidate == candidate.ToUpperInvariant()
                    ? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(candidate.ToLowerInvariant())
                    : candidate;
            }
        }

        if (!string.IsNullOrWhiteSpace(email))
        {
            var local = email.Split('@')[0];
            var parts = local.Split(new[] { '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(p => p.All(char.IsLetter) && p.Length >= 2)
                .ToArray();
            if (parts.Length >= 2)
                return string.Join(" ", parts.Select(p => char.ToUpperInvariant(p[0]) + p[1..].ToLowerInvariant()));
        }

        return null;
    }

    private static (string? Designation, string? Company, string? Headline) ExtractRoleCompanyAndHeadline(
        string[] lines, string? fullName, List<string> skills)
    {
        string? designation = null;
        string? company = null;
        string? headline = null;

        // 1. Check top header lines right below full name for headline / title
        var inExperience = false;
        foreach (var rawLine in lines.Take(12))
        {
            var line = rawLine.Trim();
            if (!string.IsNullOrEmpty(fullName) && line.Equals(fullName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (line.Contains('@') || line.Contains("http", StringComparison.OrdinalIgnoreCase)) continue;

            var matchedRole = RoleKeywords.FirstOrDefault(rk => line.Contains(rk, StringComparison.OrdinalIgnoreCase));
            if (matchedRole is not null && line.Length <= 110)
            {
                headline ??= line;
                (designation, company) = ParseTitleAndCompany(line, matchedRole);
                if (!string.IsNullOrWhiteSpace(designation)) break;
            }
        }

        // 2. Scan Experience section for current designation & company if missing company or title
        for (var idx = 0; idx < lines.Length; idx++)
        {
            var line = lines[idx].Trim();
            if (!inExperience && Regex.IsMatch(line, @"^(work\s+)?experience$|^professional\s+experience$|^employment(\s+history)?$", RegexOptions.IgnoreCase))
            {
                inExperience = true;
                continue;
            }
            if (!inExperience) continue;

            if (Regex.IsMatch(line, @"^(education|skills|projects|certifications|awards)$", RegexOptions.IgnoreCase))
                break;

            var matchedRole = RoleKeywords.FirstOrDefault(rk => line.Contains(rk, StringComparison.OrdinalIgnoreCase));
            if (matchedRole is not null && line.Length <= 120)
            {
                var (d, c) = ParseTitleAndCompany(line, matchedRole);
                designation ??= d;
                company ??= c;

                // Sometimes company name is on the immediate next line (after title + dates)
                if (string.IsNullOrWhiteSpace(company) && idx + 1 < lines.Length)
                {
                    var nextLine = lines[idx + 1].Trim();
                    if (nextLine.Length is >= 2 and <= 65 &&
                        !nextLine.StartsWith("•") &&
                        !nextLine.StartsWith("-") &&
                        !Regex.IsMatch(nextLine, @"^(responsible|built|developed|designed|led|implemented|worked|managed)", RegexOptions.IgnoreCase))
                    {
                        var compPart = Regex.Replace(nextLine, @"\s*(\||,|–|-)\s*(Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec|\d{4}|Present|Current|Remote).*$", "", RegexOptions.IgnoreCase).Trim();
                        if (compPart.Length is >= 2 and <= 55 && compPart.Split(' ').Length <= 5)
                            company = compPart;
                    }
                }
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(headline) && !string.IsNullOrWhiteSpace(designation))
        {
            headline = skills.Count > 0
                ? $"{designation} | {string.Join(", ", skills.Take(4))}"
                : designation;
        }

        return (designation, company, headline);
    }

    private static (string? Designation, string? Company) ParseTitleAndCompany(string line, string matchedRoleKeyword)
    {
        // Strip trailing date range (e.g. "Jan 2022 - Present", "2021 - 2024")
        var clean = Regex.Replace(line, @"\s*(?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Sept|Oct|Nov|Dec)?\.?\s*(?:19|20)\d{2}\s*[-–—to]+\s*(?:Present|Current|(?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Sept|Oct|Nov|Dec)?\.?\s*(?:19|20)\d{2}).*$", "", RegexOptions.IgnoreCase).Trim();

        // Check "<Role> at/@ <Company>"
        var atMatch = Regex.Match(clean, @"^(.+?)\s+(?:at|@)\s+([A-Za-z0-9][A-Za-z0-9\s&.,'\-]{1,50})$", RegexOptions.IgnoreCase);
        if (atMatch.Success)
            return (atMatch.Groups[1].Value.Trim(), atMatch.Groups[2].Value.Trim());

        // Check "<Role> | <Company>" or "<Role> - <Company>"
        var sepParts = clean.Split(new[] { " | ", " – ", " — ", " - " }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (sepParts.Length >= 2)
        {
            if (sepParts[0].Contains(matchedRoleKeyword, StringComparison.OrdinalIgnoreCase))
            {
                var comp = sepParts[1].Length <= 55 && !KnownSkills.Any(s => sepParts[1].Contains(s, StringComparison.OrdinalIgnoreCase))
                    ? sepParts[1]
                    : null;
                return (sepParts[0], comp);
            }
            if (sepParts[1].Contains(matchedRoleKeyword, StringComparison.OrdinalIgnoreCase))
                return (sepParts[1], sepParts[0].Length <= 55 ? sepParts[0] : null);
        }

        return (clean.Length <= 70 ? clean : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(matchedRoleKeyword), null);
    }

    private static double? ExtractExperienceYears(string text)
    {
        var explicitMatch = Regex.Match(text, @"(\d{1,2}(?:\.\d+)?)\s*\+?\s*(?:years?|yrs?)\s+(?:of\s+)?(?:overall\s+|total\s+|relevant\s+|professional\s+|industry\s+|work\s+)?experience", RegexOptions.IgnoreCase);
        if (explicitMatch.Success && double.TryParse(explicitMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var yrs) && yrs is > 0 and <= 45)
            return Math.Round(yrs * 2, MidpointRounding.AwayFromZero) / 2.0;

        // Calculate span from employment year ranges inside text (ignoring distant education years if possible)
        var currentYear = DateTime.UtcNow.Year;
        var expSectionMatch = Regex.Match(text, @"(?:work\s+)?experience[\s\S]{0,2500}?(?=\n(?:education|projects|certifications|$))", RegexOptions.IgnoreCase);
        var scope = expSectionMatch.Success ? expSectionMatch.Value : text;

        var startYears = new List<int>();
        var endYears = new List<int>();
        foreach (Match m in Regex.Matches(scope, @"\b(19\d{2}|20[0-3]\d)\s*[-–—to]+\s*(Present|Current|19\d{2}|20[0-3]\d)\b", RegexOptions.IgnoreCase))
        {
            if (!int.TryParse(m.Groups[1].Value, out var sy) || sy < 1985 || sy > currentYear) continue;
            var endStr = m.Groups[2].Value;
            var ey = endStr.Equals("Present", StringComparison.OrdinalIgnoreCase) || endStr.Equals("Current", StringComparison.OrdinalIgnoreCase)
                ? currentYear
                : (int.TryParse(endStr, out var parsedEy) ? Math.Min(parsedEy, currentYear) : currentYear);
            if (ey >= sy)
            {
                startYears.Add(sy);
                endYears.Add(ey);
            }
        }

        if (startYears.Count > 0)
        {
            var span = endYears.Max() - startYears.Min();
            if (span is >= 1 and <= 40) return span;
        }

        return null;
    }

    private static List<string> ExtractLocations(string[] lines)
    {
        var locations = new List<string>();
        foreach (var line in lines.Take(12))
        {
            if (line.Contains("Remote", StringComparison.OrdinalIgnoreCase) && !locations.Contains("Remote"))
                locations.Add("Remote");

            var locMatch = Regex.Match(line, @"\b([A-Z][a-zA-Z\s]{2,20},\s*(?:[A-Z]{2}|India|USA|UK|Canada|Germany|Singapore|Remote|Bengaluru|Bangalore|Hyderabad|Pune|Mumbai|Chennai|Delhi|Noida|Gurgaon))\b");
            if (locMatch.Success)
            {
                var loc = locMatch.Groups[1].Value.Trim();
                if (!locations.Contains(loc, StringComparer.OrdinalIgnoreCase))
                    locations.Add(loc);
            }
        }
        return locations.Take(3).ToList();
    }

    private static string ExtractDocxText(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
            var sb = new StringBuilder();

            var xmlEntries = zip.Entries
                .Where(e => e.FullName.StartsWith("word/header", StringComparison.OrdinalIgnoreCase) ||
                            e.FullName.Equals("word/document.xml", StringComparison.OrdinalIgnoreCase) ||
                            e.FullName.StartsWith("word/footer", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName.Contains("header") ? 0 : e.FullName.Contains("document") ? 1 : 2);

            foreach (var entry in xmlEntries)
            {
                using var stream = entry.Open();
                var doc = XDocument.Load(stream);
                foreach (var p in doc.Descendants().Where(e => e.Name.LocalName == "p"))
                {
                    var lineSb = new StringBuilder();
                    foreach (var node in p.Descendants())
                    {
                        if (node.Name.LocalName == "t") lineSb.Append(node.Value);
                        else if (node.Name.LocalName == "tab") lineSb.Append(' ');
                        else if (node.Name.LocalName == "br") lineSb.Append('\n');
                    }
                    var lineText = lineSb.ToString().Trim();
                    if (!string.IsNullOrEmpty(lineText))
                        sb.AppendLine(lineText);
                }
            }

            return sb.ToString();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ExtractLegacyDocText(byte[] bytes)
    {
        // Legacy binary .doc holds either ASCII runs or UTF-16LE runs; extract longest clean readable text
        var utf16 = Encoding.Unicode.GetString(bytes);
        var ascii = Encoding.Latin1.GetString(bytes);

        var unicodeRuns = Regex.Matches(utf16, @"[A-Za-z0-9.,;:!?@/\-+()'"" \t\r\n]{6,}")
            .Select(m => m.Value.Trim())
            .Where(s => s.Count(char.IsLetter) >= 4)
            .ToList();
        var asciiRuns = Regex.Matches(ascii, @"[A-Za-z0-9.,;:!?@/\-+()'"" \t\r\n]{6,}")
            .Select(m => m.Value.Trim())
            .Where(s => s.Count(char.IsLetter) >= 4)
            .ToList();

        var chosen = unicodeRuns.Sum(s => s.Length) >= asciiRuns.Sum(s => s.Length) ? unicodeRuns : asciiRuns;
        return string.Join("\n", chosen.Take(400));
    }

    private static string NormalizePreserveLines(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var lines = input.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var cleaned = lines
            .Select(l => Regex.Replace(l, @"[ \t]+", " ").Trim())
            .Where(l => !string.IsNullOrEmpty(l));
        return string.Join("\n", cleaned);
    }
}
