using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace ReferFlow.Infrastructure.Services;

public enum SmtpDomainStatus
{
    NoMx,
    StrictReachable,
    CatchAll,
    Blocked,
    Unavailable
}

public enum MailboxCheckOutcome
{
    Valid,
    Rejected,
    CatchAll,
    Blocked,
    NoMx,
    Error
}

public record DomainMxProbeResult(
    bool HasValidMx,
    List<string> MxHosts,
    SmtpDomainStatus SmtpStatus,
    Dictionary<string, MailboxCheckOutcome> Results);

public interface IMailboxVerifier
{
    Task<List<string>> GetMxHostsAsync(string domain, CancellationToken ct = default);
    Task<DomainMxProbeResult> ProbeBatchAsync(string domain, IReadOnlyList<string> candidateEmails, CancellationToken ct = default);
    Task<bool> HasGravatarAsync(string email, CancellationToken ct = default);
}

public class DnsSmtpMailboxVerifier : IMailboxVerifier
{
    private readonly HttpClient _http;
    private readonly ILogger? _logger;

    private static readonly TimeSpan DnsTimeout = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan SmtpConnectTimeout = TimeSpan.FromMilliseconds(3500);
    private static readonly TimeSpan SmtpIoTimeout = TimeSpan.FromMilliseconds(3500);
    private static readonly TimeSpan GravatarTimeout = TimeSpan.FromMilliseconds(2500);

    public DnsSmtpMailboxVerifier(HttpClient http, ILogger? logger = null)
    {
        _http = http;
        _logger = logger;
    }

    public async Task<List<string>> GetMxHostsAsync(string domain, CancellationToken ct = default)
    {
        var hosts = await QueryDnsMxAsync(domain, "8.8.8.8", ct);
        if (hosts.Count == 0)
            hosts = await QueryDnsMxAsync(domain, "1.1.1.1", ct);

        if (hosts.Count > 0)
            return hosts;

        // Implicit MX fallback per RFC 5321 only if domain resolves to a host
        try
        {
            var entry = await Dns.GetHostAddressesAsync(domain, ct);
            if (entry.Length > 0)
                return new List<string> { domain };
        }
        catch
        {
            // Domain does not resolve
        }

        return new List<string>();
    }

    public async Task<DomainMxProbeResult> ProbeBatchAsync(string domain, IReadOnlyList<string> candidateEmails, CancellationToken ct = default)
    {
        var results = new Dictionary<string, MailboxCheckOutcome>(StringComparer.OrdinalIgnoreCase);
        var distinct = candidateEmails
            .Where(e => !string.IsNullOrWhiteSpace(e) && e.Contains('@'))
            .Select(e => e.Trim().ToLowerInvariant())
            .Distinct()
            .ToList();

        var mxHosts = await GetMxHostsAsync(domain, ct);
        if (mxHosts.Count == 0)
        {
            foreach (var em in distinct) results[em] = MailboxCheckOutcome.NoMx;
            return new DomainMxProbeResult(false, mxHosts, SmtpDomainStatus.NoMx, results);
        }

        if (distinct.Count == 0)
            return new DomainMxProbeResult(true, mxHosts, SmtpDomainStatus.Unavailable, results);

        // Try top up to 2 MX hosts until one connects cleanly
        foreach (var mxHost in mxHosts.Take(2))
        {
            var probe = await ProbeOnSingleMxHostAsync(mxHost, domain, distinct, ct);
            if (probe.Status is SmtpDomainStatus.StrictReachable or SmtpDomainStatus.CatchAll)
                return new DomainMxProbeResult(true, mxHosts, probe.Status, probe.Outcomes);

            // If explicitly blocked by policy, remember that status
            if (probe.Status == SmtpDomainStatus.Blocked)
            {
                foreach (var em in distinct) results[em] = MailboxCheckOutcome.Blocked;
                return new DomainMxProbeResult(true, mxHosts, SmtpDomainStatus.Blocked, results);
            }
        }

        foreach (var em in distinct) results[em] = MailboxCheckOutcome.Blocked;
        return new DomainMxProbeResult(true, mxHosts, SmtpDomainStatus.Unavailable, results);
    }

    public async Task<bool> HasGravatarAsync(string email, CancellationToken ct = default)
    {
        try
        {
            var normalized = email.Trim().ToLowerInvariant();
            var hashBytes = MD5.HashData(Encoding.UTF8.GetBytes(normalized));
            var hex = Convert.ToHexString(hashBytes).ToLowerInvariant();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(GravatarTimeout);
            using var req = new HttpRequestMessage(HttpMethod.Head, $"https://www.gravatar.com/avatar/{hex}?d=404");
            using var resp = await _http.SendAsync(req, cts.Token);
            return resp.StatusCode == HttpStatusCode.OK;
        }
        catch
        {
            return false;
        }
    }

    private async Task<(SmtpDomainStatus Status, Dictionary<string, MailboxCheckOutcome> Outcomes)> ProbeOnSingleMxHostAsync(
        string mxHost, string domain, List<string> emails, CancellationToken ct)
    {
        var outcomes = new Dictionary<string, MailboxCheckOutcome>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var client = new TcpClient();
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(SmtpConnectTimeout);
            await client.ConnectAsync(mxHost, 25, connectCts.Token);

            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            await using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { AutoFlush = true, NewLine = "\r\n" };

            var banner = await ReadSmtpResponseAsync(reader, ct);
            if (banner.Code != 220)
                return (SmtpDomainStatus.Blocked, outcomes);

            var ehlo = await SendCommandAsync(writer, reader, "EHLO referflow.local", ct);
            if (ehlo.Code >= 400 || ehlo.Code == 0)
                ehlo = await SendCommandAsync(writer, reader, "HELO referflow.local", ct);
            if (ehlo.Code >= 400 || ehlo.Code == 0)
                return (SmtpDomainStatus.Blocked, outcomes);

            var mailFrom = await SendCommandAsync(writer, reader, "MAIL FROM:<verify@referflow.local>", ct);
            if (mailFrom.Code >= 400 || mailFrom.Code == 0)
                return (SmtpDomainStatus.Blocked, outcomes);

            // Domain catch-all probe using an address guaranteed not to exist
            var bogus = $"zz-rf-check-{Random.Shared.Next(10000, 99999)}@{domain}";
            var bogusResp = await SendCommandAsync(writer, reader, $"RCPT TO:<{bogus}>", ct);

            if (IsPolicyBlock(bogusResp))
                return (SmtpDomainStatus.Blocked, outcomes);

            if (bogusResp.Code is 250 or 251)
            {
                await TrySendQuitAsync(writer);
                foreach (var em in emails) outcomes[em] = MailboxCheckOutcome.CatchAll;
                return (SmtpDomainStatus.CatchAll, outcomes);
            }

            if (bogusResp.Code is not (550 or 551 or 553))
            {
                // Ambiguous / temporary defer / unknown response
                return (SmtpDomainStatus.Blocked, outcomes);
            }

            // Bogus address rejected -> server verifies real mailboxes!
            // Reset and probe candidate emails in small transactions over the same connection
            var sentInTxn = 0;
            await SendCommandAsync(writer, reader, "RSET", ct);
            var mf = await SendCommandAsync(writer, reader, "MAIL FROM:<verify@referflow.local>", ct);
            if (mf.Code >= 400 || mf.Code == 0)
                return (SmtpDomainStatus.Blocked, outcomes);

            foreach (var email in emails)
            {
                if (ct.IsCancellationRequested) break;

                if (sentInTxn >= 8)
                {
                    await SendCommandAsync(writer, reader, "RSET", ct);
                    mf = await SendCommandAsync(writer, reader, "MAIL FROM:<verify@referflow.local>", ct);
                    if (mf.Code >= 400 || mf.Code == 0) break;
                    sentInTxn = 0;
                }

                var rcpt = await SendCommandAsync(writer, reader, $"RCPT TO:<{email}>", ct);
                sentInTxn++;

                // Handle per-transaction recipient limit (452 / 503) cleanly with RSET
                if (rcpt.Code is 452 or 503)
                {
                    await SendCommandAsync(writer, reader, "RSET", ct);
                    mf = await SendCommandAsync(writer, reader, "MAIL FROM:<verify@referflow.local>", ct);
                    if (mf.Code >= 400 || mf.Code == 0) break;
                    sentInTxn = 0;
                    rcpt = await SendCommandAsync(writer, reader, $"RCPT TO:<{email}>", ct);
                    sentInTxn++;
                }

                if (IsPolicyBlock(rcpt))
                {
                    outcomes[email] = MailboxCheckOutcome.Blocked;
                    break;
                }

                if (rcpt.Code is 250 or 251)
                    outcomes[email] = MailboxCheckOutcome.Valid;
                else if (rcpt.Code is 550 or 551 or 553)
                    outcomes[email] = MailboxCheckOutcome.Rejected;
                else
                    outcomes[email] = MailboxCheckOutcome.Blocked;
            }

            await TrySendQuitAsync(writer);

            foreach (var em in emails)
                outcomes.TryAdd(em, MailboxCheckOutcome.Blocked);

            return (SmtpDomainStatus.StrictReachable, outcomes);
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "SMTP probe failed for {MxHost} ({Domain})", mxHost, domain);
            return (SmtpDomainStatus.Unavailable, outcomes);
        }
    }

    private static bool IsPolicyBlock((int Code, string Text) resp)
    {
        if (resp.Code == 0 || resp.Code == 421 || resp.Code == 450 || resp.Code == 451 || resp.Code == 554)
            return true;

        var t = resp.Text.ToLowerInvariant();
        if (t.Contains("5.7.1") || t.Contains("spamhaus") || t.Contains("block") ||
            t.Contains("blacklist") || t.Contains("policy") || t.Contains("relay") ||
            t.Contains("too many") || t.Contains("try again") || t.Contains("throttl"))
        {
            return true;
        }

        return false;
    }

    private static async Task<(int Code, string Text)> SendCommandAsync(StreamWriter writer, StreamReader reader, string cmd, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(SmtpIoTimeout);
        await writer.WriteLineAsync(cmd.AsMemory(), cts.Token);
        return await ReadSmtpResponseAsync(reader, ct);
    }

    private static async Task<(int Code, string Text)> ReadSmtpResponseAsync(StreamReader reader, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var code = 0;

        for (var i = 0; i < 20; i++)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(SmtpIoTimeout);
            var line = await reader.ReadLineAsync(cts.Token);
            if (line is null) break;

            sb.AppendLine(line);
            if (line.Length >= 3 && int.TryParse(line[..3], out var parsed))
                code = parsed;

            // Final line has space after 3-digit code (or length == 3)
            if (line.Length == 3 || (line.Length > 3 && line[3] == ' '))
                break;
        }

        return (code, sb.ToString());
    }

    private static async Task TrySendQuitAsync(StreamWriter writer)
    {
        try { await writer.WriteLineAsync("QUIT"); } catch { /* ignore */ }
    }

    private static async Task<List<string>> QueryDnsMxAsync(string domain, string dnsServer, CancellationToken ct)
    {
        var mxEntries = new List<(int Preference, string Host)>();
        try
        {
            using var udp = new UdpClient();
            var query = BuildDnsMxQuery(domain);
            await udp.SendAsync(query, query.Length, dnsServer, 53);

            var receiveTask = udp.ReceiveAsync(ct).AsTask();
            var completed = await Task.WhenAny(receiveTask, Task.Delay(DnsTimeout, ct));
            if (completed != receiveTask) return new List<string>();

            var packet = (await receiveTask).Buffer;
            if (packet.Length < 12) return new List<string>();

            var qdCount = (packet[4] << 8) | packet[5];
            var anCount = (packet[6] << 8) | packet[7];
            if (anCount == 0) return new List<string>();

            var offset = 12;
            for (var q = 0; q < qdCount && offset < packet.Length; q++)
            {
                _ = ReadDnsName(packet, ref offset);
                offset += 4; // QTYPE + QCLASS
            }

            for (var a = 0; a < anCount && offset + 12 <= packet.Length; a++)
            {
                _ = ReadDnsName(packet, ref offset);
                if (offset + 10 > packet.Length) break;

                var type = (packet[offset] << 8) | packet[offset + 1];
                var rdLength = (packet[offset + 8] << 8) | packet[offset + 9];
                offset += 10;

                if (offset + rdLength > packet.Length) break;

                if (type == 15 && rdLength >= 3) // MX
                {
                    var pref = (packet[offset] << 8) | packet[offset + 1];
                    var mxOffset = offset + 2;
                    var exchange = ReadDnsName(packet, ref mxOffset);
                    if (!string.IsNullOrWhiteSpace(exchange) && exchange != ".")
                        mxEntries.Add((pref, exchange.TrimEnd('.').ToLowerInvariant()));
                }

                offset += rdLength;
            }
        }
        catch
        {
            return new List<string>();
        }

        return mxEntries
            .OrderBy(x => x.Preference)
            .Select(x => x.Host)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string ReadDnsName(byte[] packet, ref int offset)
    {
        var sb = new StringBuilder();
        var jumped = false;
        var current = offset;
        var jumps = 0;

        while (current < packet.Length && jumps < 16)
        {
            var len = packet[current];
            if (len == 0)
            {
                if (!jumped) offset = current + 1;
                break;
            }

            if ((len & 0xC0) == 0xC0)
            {
                if (current + 1 >= packet.Length) break;
                var ptr = ((len & 0x3F) << 8) | packet[current + 1];
                if (!jumped) offset = current + 2;
                jumped = true;
                current = ptr;
                jumps++;
                continue;
            }

            current++;
            if (current + len > packet.Length) break;
            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.ASCII.GetString(packet, current, len));
            current += len;
        }

        if (!jumped && offset <= current) offset = Math.Min(packet.Length, current + 1);
        return sb.ToString();
    }

    private static byte[] BuildDnsMxQuery(string domain)
    {
        var bytes = new List<byte>
        {
            0xAB, 0xCD, // Transaction ID
            0x01, 0x00, // Standard query with recursion desired
            0x00, 0x01, // QDCOUNT = 1
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00
        };
        foreach (var label in domain.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var lb = Encoding.ASCII.GetBytes(label);
            bytes.Add((byte)lb.Length);
            bytes.AddRange(lb);
        }
        bytes.Add(0x00);
        bytes.AddRange(new byte[] { 0x00, 0x0F }); // QTYPE = MX (15)
        bytes.AddRange(new byte[] { 0x00, 0x01 }); // QCLASS = IN (1)
        return bytes.ToArray();
    }
}
