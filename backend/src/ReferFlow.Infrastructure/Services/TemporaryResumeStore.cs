using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ReferFlow.Application.Interfaces;

namespace ReferFlow.Infrastructure.Services;

public class TemporaryResumeStore : ITemporaryResumeStore
{
    private readonly ConcurrentDictionary<Guid, TemporaryResumeEntry> _entries = new();

    public TemporaryResumeEntry Create(
        Guid userId,
        Guid baseResumeVersionId,
        string originalFileName,
        string tailoredText,
        string? tailoredSummary = null)
    {
        PurgeExpired();

        var safeFileName = string.IsNullOrWhiteSpace(originalFileName)
            ? "Resume.pdf"
            : Path.GetFileName(originalFileName.Trim());
        var ext = Path.GetExtension(safeFileName).ToLowerInvariant();

        byte[] bytes;
        string contentType;
        if (ext == ".docx")
        {
            bytes = TailoredDocumentBuilder.BuildDocx(tailoredText);
            contentType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
        }
        else if (ext is ".txt" or ".md")
        {
            bytes = Encoding.UTF8.GetBytes(tailoredText ?? string.Empty);
            contentType = "text/plain";
        }
        else
        {
            // Default & .pdf -> generate clean standard multi-page PDF preserving original filename
            bytes = TailoredDocumentBuilder.BuildPdf(tailoredText);
            contentType = "application/pdf";
        }

        var entry = new TemporaryResumeEntry(
            Guid.NewGuid(),
            userId,
            baseResumeVersionId,
            safeFileName,
            contentType,
            bytes,
            DateTime.UtcNow.AddHours(2));

        _entries[entry.TempResumeId] = entry;
        return entry;
    }

    public TemporaryResumeEntry? Get(Guid userId, Guid tempResumeId)
    {
        PurgeExpired();
        if (!_entries.TryGetValue(tempResumeId, out var entry))
            return null;
        if (entry.UserId != userId || entry.ExpiresAt < DateTime.UtcNow)
            return null;
        return entry;
    }

    private void PurgeExpired()
    {
        var now = DateTime.UtcNow;
        foreach (var kv in _entries)
        {
            if (kv.Value.ExpiresAt < now)
                _entries.TryRemove(kv.Key, out _);
        }
    }
}

internal static class TailoredDocumentBuilder
{
    public static byte[] BuildDocx(string text)
    {
        var lines = NormalizeLines(text);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

        var paragraphs = new List<XElement>();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                paragraphs.Add(new XElement(w + "p"));
                continue;
            }

            var isHeading = i == 0 || IsSectionHeading(line);
            var runProps = isHeading
                ? new XElement(w + "rPr", new XElement(w + "b"), new XElement(w + "sz", new XAttribute(w + "val", i == 0 ? "28" : "22")))
                : new XElement(w + "rPr", new XElement(w + "sz", new XAttribute(w + "val", "21")));

            paragraphs.Add(new XElement(
                w + "p",
                new XElement(w + "r", runProps, new XElement(w + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), line))));
        }

        var documentXml = new XDocument(
            new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement(w + "document",
                new XAttribute(XNamespace.Xmlns + "w", w),
                new XElement(w + "body", paragraphs)));

        var contentTypesXml = """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
            </Types>
            """;

        var relsXml = """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
            </Relationships>
            """;

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteZipEntry(zip, "[Content_Types].xml", contentTypesXml);
            WriteZipEntry(zip, "_rels/.rels", relsXml);
            var docEntry = zip.CreateEntry("word/document.xml");
            using var ds = docEntry.Open();
            documentXml.Save(ds);
        }
        return ms.ToArray();
    }

    public static byte[] BuildPdf(string text)
    {
        var rawLines = NormalizeLines(text);
        var wrapped = new List<(string Line, bool Bold, int Size)>();

        for (var i = 0; i < rawLines.Count; i++)
        {
            var line = rawLines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                wrapped.Add((string.Empty, false, 10));
                continue;
            }

            var isTitle = i == 0;
            var isHeading = !isTitle && IsSectionHeading(line);
            var size = isTitle ? 14 : (isHeading ? 11 : 10);
            var maxCols = isTitle ? 76 : 96;

            foreach (var part in WrapLine(line, maxCols))
                wrapped.Add((part, isTitle || isHeading, size));
        }

        if (wrapped.Count == 0)
            wrapped.Add(("Resume", true, 12));

        // Paginate into PDF content streams (Letter 612 x 792 pt) with clean compact spacing
        var pagesContent = new List<string>();
        var current = new StringBuilder();
        double y = 754;

        foreach (var item in wrapped)
        {
            var step = string.IsNullOrEmpty(item.Line)
                ? 6
                : (item.Size >= 14 ? 18 : (item.Bold ? 15 : 12));
            if (y - step < 46 && current.Length > 0)
            {
                pagesContent.Add(current.ToString());
                current.Clear();
                y = 754;
            }

            if (!string.IsNullOrEmpty(item.Line))
            {
                var font = item.Bold ? "/F2" : "/F1";
                var safeText = EscapePdfLiteral(NormalizeToAsciiFriendly(item.Line));
                if (!string.IsNullOrEmpty(safeText))
                {
                    current.AppendFormat(
                        CultureInfo.InvariantCulture,
                        "BT {0} {1} Tf 42 {2:0.#} Td ({3}) Tj ET\n",
                        font, item.Size, y, safeText);
                }
            }

            y -= step;
        }
        if (current.Length > 0)
            pagesContent.Add(current.ToString());

        // Assemble valid %PDF-1.4 with objects:
        // 1: Catalog, 2: Pages, 3: Helvetica (F1), 4: Helvetica-Bold (F2),
        // then pairs per page (PageObj, ContentStreamObj)
        var offsets = new List<long>();
        using var pdf = new MemoryStream();

        void WriteAscii(string s)
        {
            var b = Encoding.Latin1.GetBytes(s);
            pdf.Write(b, 0, b.Length);
        }

        int AddObject(string body)
        {
            offsets.Add(pdf.Position);
            var id = offsets.Count;
            WriteAscii($"{id} 0 obj\n{body}\nendobj\n");
            return id;
        }

        WriteAscii("%PDF-1.4\n");

        var pageObjIds = new List<int>();
        var firstPageId = 5;
        for (var p = 0; p < pagesContent.Count; p++)
            pageObjIds.Add(firstPageId + p * 2);

        AddObject("<< /Type /Catalog /Pages 2 0 R >>");
        AddObject($"<< /Type /Pages /Kids [{string.Join(" ", pageObjIds.Select(id => $"{id} 0 R"))}] /Count {pageObjIds.Count} >>");
        AddObject("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        AddObject("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>");

        for (var p = 0; p < pagesContent.Count; p++)
        {
            var contentStr = pagesContent[p];
            var contentId = firstPageId + p * 2 + 1;
            AddObject($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R /F2 4 0 R >> >> /Contents {contentId} 0 R >>");
            var streamLen = Encoding.Latin1.GetByteCount(contentStr);
            AddObject($"<< /Length {streamLen} >>\nstream\n{contentStr}endstream");
        }

        var xrefPos = pdf.Position;
        WriteAscii($"xref\n0 {offsets.Count + 1}\n");
        WriteAscii("0000000000 65535 f \n");
        foreach (var off in offsets)
            WriteAscii($"{off:D10} 00000 n \n");

        WriteAscii($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF");
        return pdf.ToArray();
    }

    private static List<string> NormalizeLines(string text)
    {
        var raw = (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var result = new List<string>(raw.Length);
        var prevBlank = true;

        foreach (var line in raw)
        {
            var cleaned = StripControlAndReplacementChars(line).TrimEnd();
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                if (!prevBlank)
                {
                    result.Add(string.Empty);
                    prevBlank = true;
                }
                continue;
            }

            result.Add(cleaned);
            prevBlank = false;
        }

        if (result.Count > 0 && string.IsNullOrEmpty(result[^1]))
            result.RemoveAt(result.Count - 1);

        return result;
    }

    private static string StripControlAndReplacementChars(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (ch == '\t' || ch == '\u00A0') sb.Append(' ');
            else if (ch >= 32 && !(ch >= 127 && ch <= 159) && ch != '\uFFFD') sb.Append(ch);
        }
        return sb.ToString();
    }

    private static bool IsSectionHeading(string line)
    {
        var t = line.Trim();
        if (t.Length < 3 || t.Length > 45) return false;
        if (t == t.ToUpperInvariant() && t.Any(char.IsLetter)) return true;
        return Regex.IsMatch(t, @"^(professional summary|summary|key skills|skills|experience|work experience|education|projects|certifications):?$", RegexOptions.IgnoreCase);
    }

    private static IEnumerable<string> WrapLine(string line, int maxCols)
    {
        if (line.Length <= maxCols)
        {
            yield return line;
            yield break;
        }

        var words = line.Split(' ');
        var cur = new StringBuilder();
        foreach (var w in words)
        {
            if (cur.Length + w.Length + 1 > maxCols && cur.Length > 0)
            {
                yield return cur.ToString();
                cur.Clear();
            }
            if (cur.Length > 0) cur.Append(' ');
            cur.Append(w);
        }
        if (cur.Length > 0)
            yield return cur.ToString();
    }

    private static string NormalizeToAsciiFriendly(string s) =>
        s.Replace("—", "--")
         .Replace("–", "-")
         .Replace("•", "-")
         .Replace("▪", "-")
         .Replace("●", "-")
         .Replace("◦", "-")
         .Replace("·", "|")
         .Replace("’", "'")
         .Replace("‘", "'")
         .Replace("“", "\"")
         .Replace("”", "\"")
         .Replace("…", "...")
         .Replace("\u00A0", " ");

    private static string EscapePdfLiteral(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (ch == '\\') sb.Append(@"\\");
            else if (ch == '(') sb.Append(@"\(");
            else if (ch == ')') sb.Append(@"\)");
            else if (ch >= 32 && ch <= 126) sb.Append(ch);
        }
        return sb.ToString();
    }

    private static void WriteZipEntry(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}
