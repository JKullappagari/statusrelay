using System.Net.Sockets;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Sources;

namespace StatusRelay.Core.Notifications;

/// <summary>
/// Email over SMTP, as plain text. The usual setup is a "mailServer" setting naming an smtp connection, which holds
/// how to reach the server that sends the mail, plus "to" (comma-separated). The server settings can also be given
/// on the channel itself, as older configs do: host, port (587), from, security ("starttls", "tls" or "none"; port
/// 465 defaults to tls), then optionally username with password, or with oauthConnection naming an entra or oauth2
/// connection, which Microsoft 365 and Gmail need. A setting on the channel wins over the mail server's.
/// </summary>
public sealed class EmailChannel(ConnectionAuthenticator connections, IOptionsMonitor<StatusRelayOptions> options) : INotificationChannel
{
    private const string DefaultOAuthScope = "https://outlook.office365.com/.default";
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(30);

    public string Type => ChannelTypes.Email;

    public string? FindProblem(ChannelDefinition channel)
    {
        var (setting, problem) = Settings(channel);
        if (problem is not null) return problem;

        if (setting("to") is null) return "Email needs a 'to' setting: who gets the messages.";
        if (setting("host") is null)
            return channel.Setting("mailServer") is null
                ? "Email needs a mail server to send through. Add one under Connections and pick it here."
                : $"Mail server '{channel.Setting("mailServer")}' needs a 'host' setting.";
        if (setting("from") is null) return "Email needs a 'from' address, on the channel or its mail server.";

        var port = setting("port");
        if (port is not null && !int.TryParse(port, out _)) return $"Port '{port}' is not a number.";

        var security = setting("security");
        if (security is not null && !new[] { "starttls", "tls", "none" }.Contains(security, StringComparer.OrdinalIgnoreCase))
            return $"Security '{security}' is not supported. Use starttls, tls or none.";

        var hasUser = setting("username") is not null;
        if (hasUser && setting("password") is null && setting("oauthConnection") is null)
            return "Email has a username but no password or oauthConnection.";
        if (!hasUser && setting("oauthConnection") is not null)
            return "Email with oauthConnection also needs a username.";

        if (!MailboxAddress.TryParse(setting("from"), out _)) return "The from setting is not a valid email address.";
        if (!InternetAddressList.TryParse(setting("to"), out var to) || to.Mailboxes.Any(m => !m.Address.Contains('@')))
            return "The to setting is not a valid list of email addresses.";
        return null;
    }

    /// <summary>Looks a setting up on the channel first, then on its mail server.</summary>
    private (Func<string, string?> Setting, string? Problem) Settings(ChannelDefinition channel)
    {
        if (channel.Setting("mailServer") is not { } id) return (channel.Setting, null);

        var server = options.CurrentValue.Connections.FirstOrDefault(c => string.Equals(c.EffectiveId, id, StringComparison.OrdinalIgnoreCase));
        if (server is null) return (channel.Setting, $"There is no mail server called '{id}'.");
        if (!string.Equals(server.Kind, ConnectionKinds.Smtp, StringComparison.OrdinalIgnoreCase))
            return (channel.Setting, $"Connection '{id}' is not a mail server. Its kind must be smtp.");
        return (key => channel.Setting(key) ?? server.Setting(key), null);
    }

    public async Task SendAsync(ChannelDefinition channel, NotificationMessage message, CancellationToken ct)
    {
        var (setting, problem) = Settings(channel);
        if (problem is not null) throw new NotificationException(problem, permanent: true);

        var mail = new MimeMessage();
        mail.From.Add(MailboxAddress.Parse(setting("from")!));
        mail.To.AddRange(InternetAddressList.Parse(setting("to")!));
        // Mail headers can't hold line breaks, and provider text decides what the subject says.
        mail.Subject = message.Title.ReplaceLineEndings(" ");
        mail.Body = new TextPart("plain") { Text = message.TextWithLinks };

        // MailKit waits two minutes by default; a mail server that slow is better retried later.
        using var client = new SmtpClient { Timeout = (int)SendTimeout.TotalMilliseconds };
        try
        {
            var port = int.TryParse(setting("port"), out var configured) ? configured : 587;
            await client.ConnectAsync(setting("host")!, port, Security(setting("security"), port), ct);

            if (setting("username") is { } username)
            {
                if (setting("oauthConnection") is { } oauth)
                {
                    var token = await connections.GetAccessTokenAsync(oauth, setting("scope") ?? DefaultOAuthScope, ct);
                    await client.AuthenticateAsync(new SaslMechanismOAuth2(username, token), ct);
                }
                else
                {
                    await client.AuthenticateAsync(username, setting("password")!, ct);
                }
            }

            await client.SendAsync(mail, ct);
            await client.DisconnectAsync(true, ct);
        }
        catch (AuthenticationException)
        {
            throw new NotificationException("The mail server refused the sign-in.", permanent: true);
        }
        catch (SmtpCommandException ex)
        {
            throw new NotificationException($"The mail server refused the message ({(int)ex.StatusCode}).", permanent: (int)ex.StatusCode >= 500);
        }
        catch (Exception ex) when (ex is SmtpProtocolException or ServiceNotConnectedException or SocketException or SslHandshakeException or IOException or TimeoutException)
        {
            throw new NotificationException($"Could not talk to the mail server ({ex.GetType().Name}).");
        }
    }

    private static SecureSocketOptions Security(string? setting, int port) => setting?.ToLowerInvariant() switch
    {
        "none" => SecureSocketOptions.None,
        "tls" => SecureSocketOptions.SslOnConnect,
        "starttls" => SecureSocketOptions.StartTls,
        _ => port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls,
    };
}
