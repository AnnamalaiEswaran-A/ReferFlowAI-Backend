using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace ReferFlow.Infrastructure.Services;

/// <summary>
/// Pure-C# PDF text extractor supporting uncompressed streams, FlateDecode (zlib) streams,
/// PDF 1.5+ ObjStm object streams, literal Tj/TJ escaped strings, and Type0/Identity-H ToUnicode CMaps.
/// </summary>
internal static class PdfTextExtractor
{
    private static readonly char[] WinAnsiExtraChars =
    {
        '\u20AC', '\u0081', '\u201A', '\u0192', '\u201E', '\u2026', '\u2020', '\u2021',
        '\u02C6', '\u2030', '\u0160', '\u2039', '\u0152', '\u008D', '\u017D', '\u008F',
        '\u0090', '\u2018', '\u2019', '\u201C', '\u201D', '\u2022', '\u2013', '\u2014',
        '\u02DC', '\u2122', '\u0161', '\u203A', '\u0153', '\u009D', '\u017E', '\u0178'
    };

    private sealed class PdfCMap
    {
        public Dictionary<uint, string> TwoByte { get; } = new();
        public Dictionary<uint, string> OneByte { get; } = new();
        public bool HasTwoByte => TwoByte.Count > 0;
        public bool HasOneByte => OneByte.Count > 0;
    }

    private sealed record PdfObjectBlock(int ObjId, string Dict, byte[]? RawStream, byte[]? DecodedStream);

    public static string ExtractText(byte[] pdfBytes)
    {
        if (pdfBytes.Length == 0) return string.Empty;

        var latin1 = Encoding.Latin1.GetString(pdfBytes);
        var objects = ParseObjects(pdfBytes, latin1);

        var allMetadataTexts = new List<string> { latin1 };
        var cmapsByObjId = new Dictionary<int, PdfCMap>();
        var contentStreams = new List<string>();

        foreach (var obj in objects)
        {
            // Unpack compressed /ObjStm streams for Font/ToUnicode metadata
            if (obj.DecodedStream is { Length: > 0 } decoded)
            {
                var decText = Encoding.Latin1.GetString(decoded);

                if (IsBinaryFontOrAssetDict(obj.Dict))
                    continue;

                if (obj.Dict.Contains("/ObjStm", StringComparison.OrdinalIgnoreCase))
                {
                    allMetadataTexts.Add(decText);
                    continue;
                }

                if (decText.Contains("beginbfchar", StringComparison.Ordinal) ||
                    decText.Contains("beginbfrange", StringComparison.Ordinal))
                {
                    var cmap = ParseCMap(decText);
                    if (cmap.HasTwoByte || cmap.HasOneByte)
                        cmapsByObjId[obj.ObjId] = cmap;
                    continue;
                }

                if (LooksLikeContentStream(decText))
                    contentStreams.Add(decText);
            }
            else if (obj.RawStream is { Length: > 0 } raw)
            {
                if (IsBinaryFontOrAssetDict(obj.Dict))
                    continue;
                var rawText = Encoding.Latin1.GetString(raw);
                if (rawText.Contains("beginbfchar", StringComparison.Ordinal) ||
                    rawText.Contains("beginbfrange", StringComparison.Ordinal))
                {
                    var cmap = ParseCMap(rawText);
                    if (cmap.HasTwoByte || cmap.HasOneByte)
                        cmapsByObjId[obj.ObjId] = cmap;
                    continue;
                }

                if (LooksLikeContentStream(rawText))
                    contentStreams.Add(rawText);
            }
        }

        // Handle edge case where stream had no `N 0 obj` wrapper or regex missed dict
        if (contentStreams.Count == 0 && LooksLikeContentStream(latin1))
            contentStreams.Add(latin1);

        // Build FontObjId -> CMap and FontName (/F1, /TT0, etc.) -> CMap mappings
        var fontObjToCMap = new Dictionary<int, PdfCMap>();
        var fontNameToCMap = new Dictionary<string, PdfCMap>(StringComparer.Ordinal);
        var fallbackCMap = new PdfCMap();

        foreach (var cm in cmapsByObjId.Values)
        {
            foreach (var kv in cm.TwoByte) fallbackCMap.TwoByte.TryAdd(kv.Key, kv.Value);
            foreach (var kv in cm.OneByte) fallbackCMap.OneByte.TryAdd(kv.Key, kv.Value);
        }

        foreach (var meta in allMetadataTexts)
        {
            foreach (Match m in Regex.Matches(meta, @"(\d+)\s+\d+\s+obj\s*<<([\s\S]{0,2500}?)>>", RegexOptions.Compiled))
            {
                if (!int.TryParse(m.Groups[1].Value, out var fontObjId)) continue;
                var toUni = Regex.Match(m.Groups[2].Value, @"/ToUnicode\s+(\d+)\s+\d+\s+R");
                if (toUni.Success && int.TryParse(toUni.Groups[1].Value, out var cmapId) && cmapsByObjId.TryGetValue(cmapId, out var cmap))
                    fontObjToCMap[fontObjId] = cmap;
            }

            foreach (Match m in Regex.Matches(meta, @"(/F[A-Za-z0-9_.\-]+|/TT\d+|/C\d+_\d+)\s+(\d+)\s+\d+\s+R"))
            {
                var fontName = m.Groups[1].Value;
                if (int.TryParse(m.Groups[2].Value, out var fontObjId) && fontObjToCMap.TryGetValue(fontObjId, out var cmap))
                    fontNameToCMap.TryAdd(fontName, cmap);
            }
        }

        var sb = new StringBuilder();
        foreach (var streamText in contentStreams)
        {
            ExtractTextFromContentStream(streamText, fontNameToCMap, fallbackCMap, sb);
            sb.Append('\n');
        }

        var extracted = NormalizeExtractedLines(sb.ToString());
        if (extracted.Length >= 15) return extracted;

        // Ultimate fallback for raw ASCII literal PDFs
        var legacy = new StringBuilder();
        foreach (Match m in Regex.Matches(latin1, @"\(([^()\\]{2,200})\)"))
        {
            var frag = m.Groups[1].Value;
            if (frag.Any(char.IsLetterOrDigit))
                legacy.Append(frag).Append(' ');
        }
        return NormalizeExtractedLines(legacy.ToString());
    }

    private static List<PdfObjectBlock> ParseObjects(byte[] pdfBytes, string latin1)
    {
        var list = new List<PdfObjectBlock>();
        var matches = Regex.Matches(latin1, @"(\d+)\s+\d+\s+obj\b");

        for (var i = 0; i < matches.Count; i++)
        {
            if (!int.TryParse(matches[i].Groups[1].Value, out var objId)) continue;
            var objStart = matches[i].Index + matches[i].Length;
            var nextLimit = i + 1 < matches.Count ? matches[i + 1].Index : latin1.Length;
            var endObjIdx = latin1.IndexOf("endobj", objStart, StringComparison.Ordinal);
            var objEnd = endObjIdx >= 0 && endObjIdx < nextLimit ? endObjIdx : nextLimit;
            if (objEnd <= objStart) continue;

            var slice = latin1.Substring(objStart, Math.Min(objEnd - objStart, 8192));
            var streamMarkerIdx = FindKeywordAfterDict(latin1, objStart, objEnd, "stream");
            if (streamMarkerIdx < 0)
            {
                list.Add(new PdfObjectBlock(objId, slice, null, null));
                continue;
            }

            var dictText = latin1.Substring(objStart, streamMarkerIdx - objStart);
            var dataStart = streamMarkerIdx + 6; // after "stream"
            if (dataStart < pdfBytes.Length && pdfBytes[dataStart] == '\r') dataStart++;
            if (dataStart < pdfBytes.Length && pdfBytes[dataStart] == '\n') dataStart++;

            var endStreamIdx = IndexOfAscii(pdfBytes, "endstream"u8, dataStart, objEnd + 16);
            if (endStreamIdx < 0 || endStreamIdx <= dataStart)
            {
                list.Add(new PdfObjectBlock(objId, dictText, null, null));
                continue;
            }

            var dataEnd = endStreamIdx;
            if (dataEnd > dataStart && pdfBytes[dataEnd - 1] == '\n') dataEnd--;
            if (dataEnd > dataStart && pdfBytes[dataEnd - 1] == '\r') dataEnd--;

            var len = dataEnd - dataStart;
            if (len <= 0)
            {
                list.Add(new PdfObjectBlock(objId, dictText, null, null));
                continue;
            }

            var raw = new byte[len];
            Buffer.BlockCopy(pdfBytes, dataStart, raw, 0, len);

            byte[]? decoded = null;
            if (dictText.Contains("/FlateDecode", StringComparison.OrdinalIgnoreCase) ||
                dictText.Contains("/Fl", StringComparison.OrdinalIgnoreCase))
            {
                decoded = TryDecompressZlib(raw);
            }

            list.Add(new PdfObjectBlock(objId, dictText, raw, decoded));
        }

        return list;
    }

    private static int FindKeywordAfterDict(string text, int start, int end, string keyword)
    {
        var idx = text.IndexOf(keyword, start, end - start, StringComparison.Ordinal);
        while (idx >= 0)
        {
            var after = idx + keyword.Length;
            if (after < text.Length && (text[after] == '\r' || text[after] == '\n'))
                return idx;
            idx = text.IndexOf(keyword, after, end - after, StringComparison.Ordinal);
        }
        return -1;
    }

    private static int IndexOfAscii(byte[] haystack, ReadOnlySpan<byte> needle, int start, int maxEnd)
    {
        var limit = Math.Min(haystack.Length, maxEnd);
        if (limit - start < needle.Length) return -1;
        var idx = haystack.AsSpan(start, limit - start).IndexOf(needle);
        return idx < 0 ? -1 : start + idx;
    }

    private static byte[]? TryDecompressZlib(byte[] compressed)
    {
        try
        {
            using var src = new MemoryStream(compressed);
            using var zlib = new ZLibStream(src, CompressionMode.Decompress);
            using var dst = new MemoryStream();
            zlib.CopyTo(dst);
            return dst.ToArray();
        }
        catch
        {
            // Retry with raw DeflateStream (skipping 2-byte zlib header if present)
            try
            {
                var offset = compressed.Length > 2 && compressed[0] == 0x78 ? 2 : 0;
                using var src = new MemoryStream(compressed, offset, compressed.Length - offset);
                using var def = new DeflateStream(src, CompressionMode.Decompress);
                using var dst = new MemoryStream();
                def.CopyTo(dst);
                return dst.ToArray();
            }
            catch
            {
                return null;
            }
        }
    }

    private static bool IsBinaryFontOrAssetDict(string dictText)
        => dictText.Contains("/Length1", StringComparison.OrdinalIgnoreCase) ||
           dictText.Contains("/Subtype /Image", StringComparison.OrdinalIgnoreCase) ||
           dictText.Contains("/Subtype/Image", StringComparison.OrdinalIgnoreCase) ||
           dictText.Contains("/Type /XRef", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeContentStream(string text)
    {
        if (text.Contains("begincmap", StringComparison.Ordinal)) return false;
        var hasTextBlock = text.Contains("BT", StringComparison.Ordinal) && text.Contains("ET", StringComparison.Ordinal);
        var hasTextOp = text.Contains(" Tj", StringComparison.Ordinal) ||
                        text.Contains(")Tj", StringComparison.Ordinal) ||
                        text.Contains(">Tj", StringComparison.Ordinal) ||
                        text.Contains(" TJ", StringComparison.Ordinal) ||
                        text.Contains("]TJ", StringComparison.Ordinal);
        if (!hasTextBlock || !hasTextOp) return false;

        // Reject binary font/image streams that happen to contain accidental ASCII byte pairs
        var sampleLen = Math.Min(text.Length, 512);
        var controlCount = 0;
        for (var i = 0; i < sampleLen; i++)
        {
            var ch = text[i];
            if (ch < 32 && ch != '\n' && ch != '\r' && ch != '\t') controlCount++;
        }
        return controlCount * 10 <= sampleLen;
    }

    private static PdfCMap ParseCMap(string cmapText)
    {
        var cmap = new PdfCMap();

        foreach (Match block in Regex.Matches(cmapText, @"beginbfchar([\s\S]*?)endbfchar"))
        {
            foreach (Match line in Regex.Matches(block.Groups[1].Value, @"<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>"))
            {
                var srcHex = line.Groups[1].Value;
                var dstHex = line.Groups[2].Value;
                if (!uint.TryParse(srcHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
                    continue;
                var unicode = DecodeUtf16HexString(dstHex);
                if (srcHex.Length <= 2) cmap.OneByte[code] = unicode;
                else cmap.TwoByte[code] = unicode;
            }
        }

        foreach (Match block in Regex.Matches(cmapText, @"beginbfrange([\s\S]*?)endbfrange"))
        {
            var body = block.Groups[1].Value;

            // Array target: <start> <end> [<dst1> <dst2> ...]
            foreach (Match arr in Regex.Matches(body, @"<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>\s*\[([\s\S]*?)\]"))
            {
                var startHex = arr.Groups[1].Value;
                if (!uint.TryParse(startHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var startCode) ||
                    !uint.TryParse(arr.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var endCode))
                    continue;

                var dstMatches = Regex.Matches(arr.Groups[3].Value, @"<([0-9A-Fa-f]+)>");
                var code = startCode;
                foreach (Match dm in dstMatches)
                {
                    if (code > endCode) break;
                    var u = DecodeUtf16HexString(dm.Groups[1].Value);
                    if (startHex.Length <= 2) cmap.OneByte[code] = u;
                    else cmap.TwoByte[code] = u;
                    code++;
                }
            }

            // Sequential increment target: <start> <end> <dstStart>
            foreach (Match seq in Regex.Matches(body, @"<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>\s*<([0-9A-Fa-f]+)>"))
            {
                var startHex = seq.Groups[1].Value;
                if (!uint.TryParse(startHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var startCode) ||
                    !uint.TryParse(seq.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var endCode) ||
                    !uint.TryParse(seq.Groups[3].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var dstStart))
                    continue;

                var count = Math.Min(endCode - startCode + 1, 512);
                for (uint offset = 0; offset < count; offset++)
                {
                    var code = startCode + offset;
                    var ch = char.ConvertFromUtf32((int)(dstStart + offset));
                    if (startHex.Length <= 2) cmap.OneByte[code] = ch;
                    else cmap.TwoByte[code] = ch;
                }
            }
        }

        return cmap;
    }

    private static string DecodeUtf16HexString(string hex)
    {
        if (hex.Length % 2 != 0) hex = "0" + hex;
        var bytes = new byte[hex.Length / 2];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = byte.Parse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

        return bytes.Length == 1
            ? MapWinAnsiByte(bytes[0]).ToString()
            : Encoding.BigEndianUnicode.GetString(bytes);
    }

    private static void ExtractTextFromContentStream(
        string stream,
        Dictionary<string, PdfCMap> fontNameToCMap,
        PdfCMap fallbackCMap,
        StringBuilder sb)
    {
        PdfCMap? activeCMap = null;
        double? lastX = null;
        double? lastY = null;
        double curX = 0;
        double curY = 0;
        var movedInBlock = false;

        var numStack = new List<double>();
        var pendingText = string.Empty;
        var pendingArray = new List<(string? Text, bool IsHex, double? Kern)>();
        var inArray = false;

        var i = 0;
        var len = stream.Length;

        while (i < len)
        {
            var c = stream[i];

            if (char.IsWhiteSpace(c)) { i++; continue; }

            // PDF Comment
            if (c == '%')
            {
                while (i < len && stream[i] != '\r' && stream[i] != '\n') i++;
                continue;
            }

            // Literal string (...)
            if (c == '(')
            {
                var lit = ReadLiteralString(stream, ref i);
                if (inArray)
                    pendingArray.Add((lit, false, null));
                else
                    pendingText = lit;
                continue;
            }

            // Hex string <...> (skip << >> dict delimiters)
            if (c == '<')
            {
                if (i + 1 < len && stream[i + 1] == '<') { i += 2; continue; }
                var end = stream.IndexOf('>', i + 1);
                if (end < 0) break;
                var hex = stream.Substring(i + 1, end - i - 1);
                i = end + 1;

                var decoded = DecodeHexText(hex, activeCMap ?? (fallbackCMap.HasTwoByte || fallbackCMap.HasOneByte ? fallbackCMap : null));
                if (inArray)
                    pendingArray.Add((decoded, true, null));
                else
                    pendingText = decoded;
                continue;
            }

            if (c == '>' && i + 1 < len && stream[i + 1] == '>') { i += 2; continue; }

            if (c == '[')
            {
                inArray = true;
                pendingArray.Clear();
                i++;
                continue;
            }

            if (c == ']')
            {
                inArray = false;
                i++;
                continue;
            }

            // PDF Name token (/F1, /TT0)
            if (c == '/')
            {
                var start = i;
                i++;
                while (i < len && !char.IsWhiteSpace(stream[i]) && "()<>[]{}/%".IndexOf(stream[i]) < 0) i++;
                var name = stream.Substring(start, i - start);
                if (fontNameToCMap.TryGetValue(name, out var cmap))
                    activeCMap = cmap;
                continue;
            }

            // Number
            if (char.IsDigit(c) || c == '-' || c == '+' || c == '.')
            {
                var start = i;
                i++;
                while (i < len && (char.IsDigit(stream[i]) || stream[i] == '.' || stream[i] == '-' || stream[i] == '+')) i++;
                if (double.TryParse(stream.AsSpan(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
                {
                    if (inArray) pendingArray.Add((null, false, num));
                    else numStack.Add(num);
                }
                continue;
            }

            // Operator word
            if (char.IsLetter(c) || c == '\'' || c == '"')
            {
                var start = i;
                i++;
                while (i < len && (char.IsLetterOrDigit(stream[i]) || stream[i] == '*')) i++;
                var op = stream.Substring(start, i - start);

                switch (op)
                {
                    case "BT":
                        curX = 0;
                        curY = 0;
                        movedInBlock = false;
                        numStack.Clear();
                        break;
                    case "ET":
                        numStack.Clear();
                        break;
                    case "Td":
                    case "TD":
                        if (numStack.Count >= 2)
                        {
                            var tx = numStack[^2];
                            var ty = numStack[^1];
                            curX += tx;
                            curY += ty;
                            if (!movedInBlock && lastY.HasValue)
                            {
                                if (Math.Abs(curY - lastY.Value) > 2.5) AppendNewLineIfNeeded(sb);
                                else if (!lastX.HasValue || curX - lastX.Value > 3.5 || curX < lastX.Value - 5.0) AppendSpaceIfNeeded(sb);
                            }
                            else
                            {
                                if (Math.Abs(ty) > 2.5) AppendNewLineIfNeeded(sb);
                                else if (tx > 1.5) AppendSpaceIfNeeded(sb);
                            }
                            lastX = curX;
                            lastY = curY;
                            movedInBlock = true;
                        }
                        numStack.Clear();
                        break;
                    case "T*":
                        AppendNewLineIfNeeded(sb);
                        lastY = null;
                        movedInBlock = true;
                        numStack.Clear();
                        break;
                    case "Tm":
                        if (numStack.Count >= 6)
                        {
                            var x = numStack[^2];
                            var y = numStack[^1];
                            if (lastY.HasValue && Math.Abs(y - lastY.Value) > 2.5)
                                AppendNewLineIfNeeded(sb);
                            else if (lastX.HasValue && (x - lastX.Value > 3.5 || x < lastX.Value - 5.0))
                                AppendSpaceIfNeeded(sb);
                            curX = x;
                            curY = y;
                            lastX = x;
                            lastY = y;
                            movedInBlock = true;
                        }
                        numStack.Clear();
                        break;
                    case "Tj":
                        if (!movedInBlock && sb.Length > 0 && pendingText.Length > 0)
                            AppendSpaceIfNeeded(sb);
                        sb.Append(pendingText);
                        pendingText = string.Empty;
                        numStack.Clear();
                        break;
                    case "'":
                    case "\"":
                        AppendNewLineIfNeeded(sb);
                        sb.Append(pendingText);
                        pendingText = string.Empty;
                        numStack.Clear();
                        break;
                    case "TJ":
                        if (!movedInBlock && sb.Length > 0 && pendingArray.Count > 0)
                            AppendSpaceIfNeeded(sb);
                        foreach (var item in pendingArray)
                        {
                            if (item.Kern is < -100)
                                AppendSpaceIfNeeded(sb);
                            else if (item.Text is not null)
                                sb.Append(item.Text);
                        }
                        pendingArray.Clear();
                        numStack.Clear();
                        break;
                    default:
                        numStack.Clear();
                        break;
                }
                continue;
            }

            i++;
        }

        AppendNewLineIfNeeded(sb);
    }

    private static string ReadLiteralString(string s, ref int idx)
    {
        idx++; // skip opening '('
        var sb = new StringBuilder();
        var depth = 1;

        while (idx < s.Length && depth > 0)
        {
            var c = s[idx++];
            if (c == '\\' && idx < s.Length)
            {
                var next = s[idx++];
                switch (next)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case '\\': sb.Append('\\'); break;
                    case '(': sb.Append('('); break;
                    case ')': sb.Append(')'); break;
                    case '\r':
                        if (idx < s.Length && s[idx] == '\n') idx++;
                        break;
                    case '\n': break;
                    default:
                        if (next is >= '0' and <= '7')
                        {
                            var oct = new StringBuilder();
                            oct.Append(next);
                            for (var k = 0; k < 2 && idx < s.Length && s[idx] is >= '0' and <= '7'; k++)
                                oct.Append(s[idx++]);
                            var code = Convert.ToInt32(oct.ToString(), 8);
                            sb.Append(MapWinAnsiByte((byte)(code & 0xFF)));
                        }
                        else
                        {
                            sb.Append(next);
                        }
                        break;
                }
            }
            else if (c == '(')
            {
                depth++;
                sb.Append('(');
            }
            else if (c == ')')
            {
                depth--;
                if (depth > 0) sb.Append(')');
            }
            else
            {
                sb.Append(MapWinAnsiByte((byte)(c & 0xFF)));
            }
        }

        return sb.ToString();
    }

    private static string DecodeHexText(string rawHex, PdfCMap? cmap)
    {
        var hex = Regex.Replace(rawHex, @"\s+", "");
        if (hex.Length < 2) return string.Empty;
        if (hex.Length % 2 != 0) hex += "0";

        // 2-byte Identity-H CMap decoding (standard Word/Chrome/Skia PDF font subset format)
        if (cmap is not null && cmap.HasTwoByte && hex.Length % 4 == 0)
        {
            var sb = new StringBuilder(hex.Length / 4);
            var matched = 0;
            for (var i = 0; i + 4 <= hex.Length; i += 4)
            {
                var code = uint.Parse(hex.AsSpan(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (cmap.TwoByte.TryGetValue(code, out var str))
                {
                    sb.Append(str);
                    matched++;
                }
                else if (cmap.OneByte.TryGetValue(code & 0xFF, out var oneStr))
                {
                    sb.Append(oneStr);
                    matched++;
                }
                else if (code is >= 32 and <= 126)
                {
                    sb.Append((char)code);
                }
            }
            if (matched > 0) return sb.ToString();
        }

        // 1-byte CMap decoding
        if (cmap is not null && cmap.HasOneByte)
        {
            var sb = new StringBuilder(hex.Length / 2);
            var matched = 0;
            for (var i = 0; i + 2 <= hex.Length; i += 2)
            {
                var code = uint.Parse(hex.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (cmap.OneByte.TryGetValue(code, out var str))
                {
                    sb.Append(str);
                    matched++;
                }
                else
                {
                    sb.Append(MapWinAnsiByte((byte)code));
                }
            }
            if (matched > 0) return sb.ToString();
        }

        // UTF-16BE with BOM or 00-padded ASCII hex
        var bytes = new byte[hex.Length / 2];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = byte.Parse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        if (bytes.Length >= 4 && bytes.Length % 2 == 0)
        {
            var evenZeros = 0;
            for (var i = 0; i < bytes.Length; i += 2)
                if (bytes[i] == 0) evenZeros++;
            if (evenZeros * 2 >= bytes.Length - 2)
                return Encoding.BigEndianUnicode.GetString(bytes);
        }

        var ansiSb = new StringBuilder(bytes.Length);
        foreach (var b in bytes)
        {
            if (b >= 32 || b == '\n' || b == '\r' || b == '\t')
                ansiSb.Append(MapWinAnsiByte(b));
        }
        return ansiSb.ToString();
    }

    private static char MapWinAnsiByte(byte b)
        => b is >= 0x80 and <= 0x9F ? WinAnsiExtraChars[b - 0x80] : (char)b;

    private static void AppendSpaceIfNeeded(StringBuilder sb)
    {
        if (sb.Length > 0 && sb[^1] != ' ' && sb[^1] != '\n')
            sb.Append(' ');
    }

    private static void AppendNewLineIfNeeded(StringBuilder sb)
    {
        if (sb.Length > 0 && sb[^1] != '\n')
            sb.Append('\n');
    }

    private static string NormalizeExtractedLines(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var lines = input.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var cleaned = lines
            .Select(l => Regex.Replace(l, @"[ \t]+", " ").Trim())
            .Where(l => !string.IsNullOrEmpty(l));
        return string.Join("\n", cleaned);
    }
}
