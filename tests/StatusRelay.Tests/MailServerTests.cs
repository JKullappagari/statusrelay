using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StatusRelay.Core.Configuration;
using StatusRelay.Core.Model;
using StatusRelay.Core.Notifications;
using StatusRelay.Core.Sources;
using StatusRelay.Core.Storage;
using Xunit;

namespace StatusRelay.Tests;

/// <summary>Runs only with a real mail server: STATUSRELAY_TEST_MAIL holds "host,smtpPort,imapPort", as it does in CI.</summary>
public sealed class MailServerFactAttribute : FactAttribute
{
    public MailServerFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("STATUSRELAY_TEST_MAIL")))
            Skip = "No test mail server. Set STATUSRELAY_TEST_MAIL.";
    }
}

/// <summary>The whole path through real SMTP and IMAP, against GreenMail. Each test gets its own mailbox.</summary>
public sealed class MailServerTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "statusrelay-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _user = "u" + Guid.NewGuid().ToString("N")[..12];

    private (string Host, string Smtp, string Imap) Server
    {
        get
        {
            var parts = Environment.GetEnvironmentVariable("STATUSRELAY_TEST_MAIL")!.Split(',');
            return (parts[0], parts[1], parts[2]);
        }
    }

    private ChannelDefinition Mailer(string subjectPrefix = "") => new()
    {
        Name = "Mail",
        Type = "email",
        Title = subjectPrefix + "{title}",
        Body = "{message}",
        Settings =
        {
            ["host"] = Server.Host,
            ["port"] = Server.Smtp,
            ["security"] = "none",
            ["from"] = "status@vendor.example",
            ["to"] = $"{_user}@example.test",
        },
    };

    private StatusRelayOptions Options_() => new()
    {
        Connections =
        [
            new ConnectionDefinition
            {
                Id = "mailbox",
                Kind = "imap",
                Settings = { ["host"] = Server.Host, ["port"] = Server.Imap, ["security"] = "none", ["username"] = $"{_user}@example.test", ["password"] = "anything" },
            },
            new ConnectionDefinition
            {
                Id = "outbox",
                Kind = "smtp",
                Settings = { ["host"] = Server.Host, ["port"] = Server.Smtp, ["security"] = "none", ["from"] = "status@vendor.example" },
            },
        ],
    };

    private ConnectionAuthenticator Auth(StatusRelayOptions options) =>
        new(new HandlerFactory(new RecordingHandler()), new StaticOptions(options), TimeProvider.System);

    private Task Send(string title, string message) =>
        new EmailChannel(Auth(Options_()), new StaticOptions(Options_())).SendAsync(Mailer(), MessageRenderer.Render(Mailer(), Samples.Event(title: title) with { Message = message }, null), CancellationToken.None);

    private static readonly SourceDefinition Source = new()
    {
        Name = "Vendor",
        Type = "email",
        Url = "https://vendor.example",
        Connection = "mailbox",
        Settings = { ["from"] = "vendor.example" },
    };

    private async Task<(EmailAdapter Adapter, ImapMailboxReader Reader, SqliteStatusStore Store)> Reading()
    {
        var options = Options_();
        var reader = new ImapMailboxReader(new StaticOptions(options), Auth(options));
        var store = new SqliteStatusStore(Options.Create(options), new DataFolder(_folder), NullLogger<SqliteStatusStore>.Instance);
        await store.InitializeAsync(CancellationToken.None);
        return (new EmailAdapter(reader, store), reader, store);
    }

    [MailServerFact]
    public async Task Email_sent_over_smtp_is_read_over_imap_and_moved_so_it_is_not_read_twice()
    {
        var (adapter, reader, store) = await Reading();
        await Send("[Investigating] Slow search", "We are looking into it.");

        var first = await adapter.FetchAsync(Source, CancellationToken.None);
        var incident = first.Incidents.Single();
        Assert.Equal(IncidentState.Investigating, incident.State);
        Assert.Contains("looking into it", incident.LatestMessage);
        await store.SaveSourceAsync(new SourceState { SourceId = Source.EffectiveId, Name = "Vendor", Snapshot = first }, CancellationToken.None);

        Assert.Empty(await reader.ReadAsync(Source, CancellationToken.None));

        await Send("[Resolved] Slow search", "All clear.");
        var second = await adapter.FetchAsync(Source, CancellationToken.None);
        Assert.Empty(second.Incidents);
    }

    [MailServerFact]
    public async Task A_channel_with_a_mail_server_only_needs_recipients()
    {
        var (adapter, _, _) = await Reading();
        var options = Options_();
        var channel = new ChannelDefinition { Name = "Mail", Type = "email", Title = "{title}", Settings = { ["mailServer"] = "outbox", ["to"] = $"{_user}@example.test" } };
        var email = new EmailChannel(Auth(options), new StaticOptions(options));
        Assert.Null(email.FindProblem(channel));

        await email.SendAsync(channel, MessageRenderer.Render(channel, Samples.Event(title: "[Investigating] Slow search"), null), CancellationToken.None);

        Assert.Single((await adapter.FetchAsync(Source, CancellationToken.None)).Incidents);
    }

    [MailServerFact]
    public async Task Mail_from_anyone_else_is_left_in_the_inbox()
    {
        var (adapter, reader, _) = await Reading();
        var strict = new SourceDefinition { Name = "Vendor", Type = "email", Url = "https://vendor.example", Connection = "mailbox", Settings = { ["from"] = "someone-else.example" } };
        await Send("[Investigating] Slow search", "Looking.");

        var snapshot = await adapter.FetchAsync(strict, CancellationToken.None);

        Assert.Empty(snapshot.Incidents);
        Assert.Single(await reader.ReadAsync(strict, CancellationToken.None));
    }

    [MailServerFact]
    public async Task Only_the_text_of_a_mail_with_an_attachment_is_read()
    {
        var (_, reader, _) = await Reading();
        var body = new MimeKit.BodyBuilder { TextBody = "We are looking into it." };
        body.Attachments.Add("logs.bin", new byte[512 * 1024]);
        var mail = new MimeKit.MimeMessage { Subject = "[Investigating] Slow search", Body = body.ToMessageBody() };
        mail.From.Add(MimeKit.MailboxAddress.Parse("status@vendor.example"));
        mail.To.Add(MimeKit.MailboxAddress.Parse($"{_user}@example.test"));
        mail.MessageId = "root@vendor.example";
        using (var smtp = new MailKit.Net.Smtp.SmtpClient())
        {
            await smtp.ConnectAsync(Server.Host, int.Parse(Server.Smtp), MailKit.Security.SecureSocketOptions.None);
            await smtp.SendAsync(mail);
            await smtp.DisconnectAsync(true);
        }

        var item = (await reader.ReadAsync(Source, CancellationToken.None)).Single();

        Assert.Equal("status@vendor.example", item.From);
        Assert.Equal("[Investigating] Slow search", item.Subject);
        Assert.Equal("We are looking into it.", item.Body.Trim());
        Assert.Equal("root@vendor.example", item.MessageId);
    }

    [MailServerFact]
    public async Task Non_ascii_text_survives_the_trip()
    {
        var (adapter, _, _) = await Reading();
        await Send("[Investigating] Bogotá ☁ outage", "Résumé: 東京 affected.");

        var incident = (await adapter.FetchAsync(Source, CancellationToken.None)).Incidents.Single();

        Assert.Contains("Bogotá ☁", incident.Title);
        Assert.Contains("東京", incident.LatestMessage);
    }

    [MailServerFact]
    public async Task A_wrong_password_is_a_clear_failure()
    {
        var options = Options_();
        options.Connections[0].Settings["password"] = "";
        var reader = new ImapMailboxReader(new StaticOptions(options), Auth(options));
        await Assert.ThrowsAsync<SourceFormatException>(() => reader.ReadAsync(Source, CancellationToken.None));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }
}
