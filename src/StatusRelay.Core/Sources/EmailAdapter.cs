using System.Text.RegularExpressions;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;
using StatusRelay.Core.Storage;

namespace StatusRelay.Core.Sources;

/// <summary>One email from a vendor, reduced to what matters.</summary>
public sealed record MailItem(string Id, string From, string Subject, string Body, DateTimeOffset Date, string? MessageId, IReadOnlyList<string> References);

/// <summary>The mailbox behind an email source.</summary>
public interface IMailboxReader
{
    /// <summary>Unprocessed mail in the mailbox, oldest first.</summary>
    Task<IReadOnlyList<MailItem>> ReadAsync(SourceDefinition source, CancellationToken ct);

    /// <summary>Moves mail to the processed folder, so nothing is read twice.</summary>
    Task MarkProcessedAsync(SourceDefinition source, IReadOnlyList<string> ids, CancellationToken ct);
}

/// <summary>
/// For vendors that only send email updates. Polls a dedicated mailbox on the source's schedule.
/// Settings: from (comma-separated senders, part of the address is enough), subject (a pattern), processedFolder.
/// Follow-ups join the same incident through their References header, or else their subject.
/// </summary>
public sealed partial class EmailAdapter(IMailboxReader mailbox, IStatusStore store) : ISourceAdapter
{
    private static readonly TimeSpan SubjectTimeout = TimeSpan.FromSeconds(1);

    public string Type => SourceTypes.Email;

    public async Task<SourceSnapshot> FetchAsync(SourceDefinition source, CancellationToken cancellationToken)
    {
        var mail = await mailbox.ReadAsync(source, cancellationToken);
        var matching = mail.Where(m => Matches(m, source.Setting("from"), source.Setting("subject"))).ToList();
        var previous = store.GetSource(source.EffectiveId)?.Snapshot;
        var snapshot = Apply(previous, matching, source);

        // Moved only once they are understood. Mail that no rule matches stays where it is, for someone to look at.
        if (matching.Count > 0) await mailbox.MarkProcessedAsync(source, matching.Select(m => m.Id).ToList(), cancellationToken);
        return snapshot;
    }

    public static bool Matches(MailItem mail, string? from, string? subject)
    {
        if (from is not null && !from.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(f => mail.From.Contains(f, StringComparison.OrdinalIgnoreCase)))
            return false;
        if (subject is null) return true;

        try
        {
            // The pattern comes from config and the subject from whoever sent the mail. Without backtracking, matching
            // takes time in proportion to the subject's length, whatever the pattern; the timeout stays as a backstop.
            try
            {
                return Regex.IsMatch(mail.Subject, subject, RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, SubjectTimeout);
            }
            catch (NotSupportedException)
            {
                // Lookarounds and backreferences need backtracking; such patterns keep working, limited by the timeout.
                return Regex.IsMatch(mail.Subject, subject, RegexOptions.IgnoreCase, SubjectTimeout);
            }
        }
        catch (ArgumentException)
        {
            throw new SourceFormatException($"The subject pattern \"{subject}\" is not valid.");
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    public static SourceSnapshot Apply(SourceSnapshot? previous, IReadOnlyList<MailItem> mail, SourceDefinition source)
    {
        var incidents = (previous?.Incidents ?? []).ToDictionary(i => i.ExternalId, StringComparer.Ordinal);

        foreach (var item in mail.OrderBy(m => m.Date))
        {
            var text = AdapterSupport.PlainText(item.Body, 2000) ?? "";
            var state = StatusText.FirstStateIn(item.Subject);
            if (state == IncidentState.Unknown) state = StatusText.FirstStateIn(text);

            // The first message of a thread is its identity. Otherwise the subject, once "Re:" and status words are gone.
            var id = item.References.FirstOrDefault() is { Length: > 0 } root ? root : ThreadKey(item.Subject);
            var known = incidents.GetValueOrDefault(id) ?? incidents.Values.FirstOrDefault(i => i.Title.Length > 0 && ThreadKey(i.Title) == ThreadKey(item.Subject));
            if (known is not null) id = known.ExternalId;

            if (state.IsClosed())
            {
                incidents.Remove(id);
                continue;
            }

            if (state == IncidentState.Unknown) state = known?.State ?? IncidentState.Investigating;
            var update = new IncidentUpdate(item.Date, state, AdapterSupport.PlainText(item.Body));
            incidents[id] = new IncidentInfo
            {
                ExternalId = id,
                Title = known?.Title ?? CleanTitle(item.Subject),
                State = state,
                Impact = state.IsMaintenance() ? ServiceHealth.Maintenance : known?.Impact ?? ImpactFrom(item.Subject + " " + text),
                StartedAt = known?.StartedAt ?? item.Date,
                UpdatedAt = item.Date,
                LatestMessage = update.Message,
                Updates = AdapterSupport.NewestUpdates([update, .. known?.Updates ?? []]),
            };
        }

        var (components, kept) = AdapterSupport.ApplyFilter(source, [], incidents.Values.ToList());
        return new SourceSnapshot
        {
            Overall = AdapterSupport.DeriveOverall(components, kept),
            Description = "Read from email.",
            Components = components,
            Incidents = kept,
        };
    }

    private static ServiceHealth ImpactFrom(string text)
    {
        if (text.Contains("major outage", StringComparison.OrdinalIgnoreCase)) return ServiceHealth.MajorOutage;
        if (text.Contains("outage", StringComparison.OrdinalIgnoreCase)) return ServiceHealth.PartialOutage;
        return ServiceHealth.Degraded;
    }

    private static string CleanTitle(string subject) => ReplyPrefix().Replace(subject, "").Trim();

    private static string ThreadKey(string subject) =>
        Whitespace().Replace(StatusWords().Replace(CleanTitle(subject), " "), " ").Trim().ToLowerInvariant();

    [GeneratedRegex(@"^\s*((re|fw|fwd)\s*:\s*)+", RegexOptions.IgnoreCase)]
    private static partial Regex ReplyPrefix();

    [GeneratedRegex(@"\[?\b(investigating|identified|monitoring|resolved|update|updated|scheduled|completed|in progress|maintenance)\b\]?:?", RegexOptions.IgnoreCase)]
    private static partial Regex StatusWords();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}

/// <summary>
/// Reads mail over IMAP with MailKit. The source's connection has kind "imap": host, port (993), security (tls, starttls or none), username,
/// then either password, or oauthConnection naming an entra or oauth2 connection (Microsoft 365 and Gmail need OAuth).
/// </summary>
public sealed class ImapMailboxReader(Microsoft.Extensions.Options.IOptionsMonitor<StatusRelayOptions> options, ConnectionAuthenticator connections) : IMailboxReader
{
    private const string DefaultProcessedFolder = "StatusRelay processed";
    private const int MaxPerPoll = 100;

    public async Task<IReadOnlyList<MailItem>> ReadAsync(SourceDefinition source, CancellationToken ct)
    {
        using var client = await ConnectAsync(source, ct);
        var inbox = client.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadOnly, ct);

        var uids = await inbox.SearchAsync(SearchQuery.All, ct);
        var items = new List<MailItem>();
        if (uids.Count > 0)
        {
            // Headers and the message's layout first, then only its text, so attachments are never downloaded.
            var summaries = await inbox.FetchAsync(uids.Take(MaxPerPoll).ToList(),
                MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.BodyStructure
                | MessageSummaryItems.References | MessageSummaryItems.InternalDate, ct);
            foreach (var summary in summaries.OrderBy(s => s.UniqueId.Id))
            {
                var envelope = summary.Envelope;
                items.Add(new MailItem(
                    summary.UniqueId.ToString(),
                    envelope?.From.Mailboxes.FirstOrDefault()?.Address ?? "",
                    envelope?.Subject ?? "",
                    await ReadTextAsync(inbox, summary, ct),
                    envelope?.Date ?? summary.InternalDate ?? DateTimeOffset.MinValue,
                    envelope?.MessageId?.Trim('<', '>'),
                    summary.References?.ToList() ?? []));
            }
        }
        await client.DisconnectAsync(true, ct);
        return items;
    }

    /// <summary>The plain-text part, else the HTML part, else nothing. Only that part is downloaded.</summary>
    private static async Task<string> ReadTextAsync(IMailFolder folder, IMessageSummary summary, CancellationToken ct)
    {
        // TextBody and HtmlBody follow the message's own layout rules; some servers describe parts in a way they skip,
        // so any text part that isn't an attachment will do.
        var texts = summary.BodyParts.OfType<BodyPartText>().Where(p => !p.IsAttachment).ToList();
        BodyPart? part = summary.TextBody ?? summary.HtmlBody ?? texts.FirstOrDefault(p => p.IsPlain) ?? texts.FirstOrDefault(p => p.IsHtml);
        if (part is null) return "";

        // Just that part's bytes, decoded with the encoding and character set the server listed. Building the part
        // from its own MIME headers (GetBodyPartAsync) depends on the server returning them well, and not all do.
        var stream = await folder.GetStreamAsync(summary.UniqueId, part, ct);
        var text = new TextPart(part.ContentType.MediaSubtype ?? "plain");
        if (part.ContentType.Charset is { } charset) text.ContentType.Charset = charset;
        var encoding = part is BodyPartBasic basic && MimeKit.Utils.MimeUtils.TryParse(basic.ContentTransferEncoding, out ContentEncoding parsed)
            ? parsed
            : ContentEncoding.Default;
        text.Content = new MimeContent(stream, encoding);
        return text.Text ?? "";
    }

    public async Task MarkProcessedAsync(SourceDefinition source, IReadOnlyList<string> ids, CancellationToken ct)
    {
        using var client = await ConnectAsync(source, ct);
        var inbox = client.Inbox;
        await inbox.OpenAsync(FolderAccess.ReadWrite, ct);

        var name = source.Setting("processedFolder") ?? DefaultProcessedFolder;
        var root = client.GetFolder(client.PersonalNamespaces[0]);
        IMailFolder target;
        try
        {
            target = await root.GetSubfolderAsync(name, ct);
        }
        catch (FolderNotFoundException)
        {
            target = await root.CreateAsync(name, true, ct)
                ?? throw new SourceFormatException($"The mail server would not create the folder \"{name}\".");
        }

        await inbox.MoveToAsync(ids.Select(UniqueId.Parse).ToList(), target, ct);
        await client.DisconnectAsync(true, ct);
    }

    /// <summary>Port 993 uses TLS from the start. Anything else must upgrade with STARTTLS, unless security is set to none: a password never goes in the clear by accident.</summary>
    private static SecureSocketOptions Security(string? setting, int port) => setting?.ToLowerInvariant() switch
    {
        "none" => SecureSocketOptions.None,
        "tls" => SecureSocketOptions.SslOnConnect,
        "starttls" => SecureSocketOptions.StartTls,
        _ => port == 993 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
    };

    public async Task<ImapClient> ConnectAsync(SourceDefinition source, CancellationToken ct)
    {
        var connection = options.CurrentValue.Connections.FirstOrDefault(c => string.Equals(c.EffectiveId, source.Connection, StringComparison.OrdinalIgnoreCase) && string.Equals(c.Kind, ConnectionKinds.Imap, StringComparison.OrdinalIgnoreCase))
            ?? throw new SourceFormatException("An email source needs a connection of kind imap.");
        var host = connection.Setting("host") ?? throw new SourceFormatException($"Connection '{connection.EffectiveId}' needs a 'host' setting.");
        var username = connection.Setting("username") ?? throw new SourceFormatException($"Connection '{connection.EffectiveId}' needs a 'username' setting.");

        var client = new ImapClient();
        try
        {
            var port = int.TryParse(connection.Setting("port"), out var configured) ? configured : 993;
            await client.ConnectAsync(host, port, Security(connection.Setting("security"), port), ct);
            if (connection.Setting("oauthConnection") is { } oauth)
            {
                var scope = connection.Setting("scope") ?? "https://outlook.office365.com/.default";
                var token = await connections.GetAccessTokenAsync(oauth, scope, ct);
                await client.AuthenticateAsync(new SaslMechanismOAuth2(username, token), ct);
            }
            else
            {
                var password = connection.Setting("password") ?? throw new SourceFormatException($"Connection '{connection.EffectiveId}' needs a 'password' or 'oauthConnection' setting.");
                await client.AuthenticateAsync(username, password, ct);
            }
            return client;
        }
        catch (AuthenticationException)
        {
            client.Dispose();
            throw new SourceFormatException($"The mail server refused the sign-in for connection '{connection.EffectiveId}'.");
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}
