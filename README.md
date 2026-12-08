# StatusRelay

Self-hosted status page aggregator: watch the third-party providers you depend on and see all of their incidents in one place.

StatusRelay reads the public status pages of your providers (GitHub, Cloudflare, Atlassian, Azure, OpenAI and many more), shows their health on one dashboard, and keeps a history of every change: new incidents, updates, resolutions, maintenance windows and component status changes.

> **Status: early development (v0.1).** Most of the design is built; see the [roadmap](#roadmap) for what is not, and for what has not been tried against real services yet.

## What it does

- **One dashboard for every provider.** A one-line answer at the top ("All 14 providers are working normally" or "GitHub is having problems"), a lamp per provider, open incidents and maintenance with their earlier updates, and a history of changes you can filter by provider, severity and date.
- **Paste a status page address.** Most status pages run on a handful of platforms. StatusRelay recognises them and reads their data directly, so adding a provider is usually just its URL.
- **Only the parts you use.** Filter a provider to the components or regions you care about, for example only Grafana Cloud's Singapore region.
- **Change detection.** Each check is compared with the last one, so you see what changed rather than a wall of text.
- **No database to set up.** State and history are kept in one SQLite file on a single volume, created on first start. PostgreSQL is an option if you prefer it.
- **Few packages.** Apart from the database drivers, OpenID Connect and Windows sign-in, MailKit for email, YamlDotNet and AngleSharp for page watching, the app uses only the .NET shared framework.
- **Notifications with their own rules.** Send to email, Microsoft Teams, Slack, Discord, ntfy, any webhook or Apprise, and choose per channel which providers, components, severities and event types it gets.
- **Polite to providers.** Repeat requests ask whether anything has changed, and a source that keeps failing is checked less often, up to once an hour.

## Supported sources

| Type | Use it for | What to configure |
|---|---|---|
| `statuspage` | Atlassian Statuspage: GitHub, Cloudflare, Atlassian, Twilio, Grafana, SendGrid, ABBYY, Port and thousands more | Status page URL |
| `statusio` | Status.io pages: HaloITSM, Discourse, Let's Encrypt | Status page URL (the page id is found automatically, or set `pageId`) |
| `incidentio` | incident.io pages, for example OpenAI | Status page URL (reads its RSS feed), or set `widgetUrl` to use the Widget API |
| `adminlabs` | AdminLabs pages, for example Document360 | Status page URL (the page id is found automatically, or set `pageId`) |
| `rss` | Any RSS or Atom feed, for example Azure status | Feed URL |
| `json` | Any JSON feed or REST API | URL plus field paths (see below) |
| `auto` | Not sure | Status page URL; StatusRelay detects the type on the first check |

## Quick start with Docker

```bash
git clone https://github.com/JKullappagari/statusrelay.git
cd statusrelay
cp config/statusrelay.example.json config/statusrelay.json   # then edit the list of sources
docker compose up -d
```

Open <http://localhost:8080>. Edits to `config/statusrelay.json` are picked up without a restart.

## Run from source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
cp config/statusrelay.example.json config/statusrelay.json
dotnet run --project src/StatusRelay.Web
```

Open <http://localhost:5080>. Run the tests with `dotnet test`.

To run on Windows behind IIS, see [docs/iis.md](docs/iis.md).

## Configuration

Settings come from, in order of priority: environment variables, `config/statusrelay.json`, then `appsettings.json`. Environment variables use double underscores, for example `StatusRelay__DefaultPollInterval=00:03:00`.

### General settings

| Setting | Default | Meaning |
|---|---|---|
| `StatusRelay:ConfigFile` | `config/statusrelay.json` | File holding your sources |
| `StatusRelay:DataPath` | `data` | Folder for the database |
| `StatusRelay:DefaultPollInterval` | `00:05:00` | How often to check a source that does not set its own interval |
| `StatusRelay:MinimumPollInterval` | `00:01:00` | Lowest interval allowed, to be polite to providers |
| `StatusRelay:RequestTimeout` | `00:00:30` | Timeout for each request |
| `StatusRelay:MaxResponseMegabytes` | `32` | Largest answer read from a provider or feed; a bigger one fails |
| `StatusRelay:MaxConcurrentPolls` | `4` | Sources checked at the same time |
| `StatusRelay:MaxEvents` | `5000` | Changes kept in history |
| `StatusRelay:UserAgent` | `StatusRelay/0.1 (...)` | Identifies StatusRelay to providers |
| `StatusRelay:AllowSourceDetection` | `true` | Enables the "Add a provider" helper on the dashboard |

### Sources

```json
{
  "StatusRelay": {
    "Sources": [
      { "Name": "GitHub", "Type": "statuspage", "Url": "https://www.githubstatus.com" },
      {
        "Name": "Grafana Cloud",
        "Type": "statuspage",
        "Url": "https://status.grafana.com",
        "PollInterval": "00:03:00",
        "Components": [ "Singapore", "Alerting" ]
      },
      { "Name": "HaloITSM", "Type": "statusio", "Url": "https://status.haloservicesolutions.com", "Components": [ "APAC" ] },
      { "Name": "Azure", "Type": "rss", "Url": "https://azure.status.microsoft/en-us/status/feed/" }
    ]
  }
}
```

| Field | Meaning |
|---|---|
| `Name` | Display name |
| `Id` | Optional stable id; defaults to a slug of the name |
| `Type` | One of the types above |
| `Url` | Status page or feed address |
| `PollInterval` | Optional, overrides the default |
| `Enabled` | `false` to pause a source |
| `Components` | Optional filter. Only components whose name (or "Group / Name") contains one of these values are shown, and the provider's health is worked out from those alone |
| `Settings` | Type-specific settings |

### Storage

SQLite is the default and needs no setup. To use PostgreSQL, for example because you already run and back up a database server:

```json
"Database": { "Provider": "postgres", "ConnectionString": "env:STATUSRELAY_DB" }
```

`docker-compose.postgres.yml` is a working example. Tables are created on first start, and the app keeps trying until the database is reachable, with `/health` reporting unhealthy meanwhile. Sign-in cookie keys still live in the data folder, so keep it on a volume. An existing SQLite history is not copied across: providers repopulate on their first check, but past history starts again. If two copies share a database, for example during a rolling deployment, only one is active: it holds a lease in the database, renewed every few seconds, and does all polling and sending. The other serves the dashboard and takes over within about 30 seconds if the active one stops, so alerts are never sent twice. The lease is timed by the database server's clock, so copies on machines whose clocks disagree still agree on which one is active. Inbound webhooks can reach any copy: each update to a source is made under a lock in the database, so two arriving at different copies at once are applied one after the other. 
To use SQL Server, set `Provider` to `sqlserver` with a normal connection string in the same way. The database must already exist. Everything above applies to it too.

### Metrics

For Prometheus, set `Metrics` to `{ "Enabled": true, "Token": "env:METRICS_TOKEN" }` and scrape `/metrics` with that bearer token. It reports each source's health and last successful read, open incidents, and each channel's waiting and failed messages. Without a `Token`, anyone who can reach the address can read them.

### YAML

`config/statusrelay.yaml` holds the same settings as the JSON file, reloads the same way, and wins where both set a value. Point to another file with `StatusRelay:YamlFile`.

`GET /api/config/export` (admin) returns your sources, channels, connections and advisory settings as YAML, ready to commit. Sign-in settings are left out, and so is anything that could be a secret: a channel's address, and settings with names like password, token, key or url, unless they are only an `env:` or `file:` reference. After importing an export, add those back as references.

### Plugins

To add a source type or channel without changing StatusRelay, build a class library that references `StatusRelay.Core`, implement `ISourceAdapter` or `INotificationChannel`, and put the DLL in the `plugins` folder (`StatusRelay:PluginsPath`). In Docker, mount it at `/app/plugins`. Plugins load at startup. A plugin runs with all the rights of the app, including access to your secrets, so only install ones you trust.

### Other kinds of source

| Type | For | Settings |
|---|---|---|
| `azuredevops` | Azure DevOps health. `Url`: `https://status.dev.azure.com` | `geographies`, such as `APAC`. Filter with `Components`, such as `Core services / Asia Pacific` |
| `zendesk` | Zendesk. `Url`: `https://status.zendesk.com` | Zendesk allows 10 requests a minute |
| `microsoft365` | Microsoft 365 service health through Microsoft Graph. `Url` is only a link. Needs an `entra` connection whose app has `ServiceHealth.Read.All` and admin consent | |
| `azureservicehealth` | Azure Service Health for your own subscriptions. `Url` is only a link. Needs an `entra` connection with Reader access | `subscriptions`, comma-separated |
| `httpprobe` | Uptime check for a plain endpoint. Failing twice in a row counts as an outage | `expectedStatus` (default any 2xx), `contains`, `retryDelaySeconds` |
| `pagechange` | A status page with no feed. Alerts when its visible text changes. Its health stays unknown, because a change can't be interpreted | `selector` is a CSS selector for the part to watch; `startMarker` and `endMarker` watch only the text between them; `ignore` is a pattern to remove, such as a clock |
| `inbound` | Providers that push updates; see [webhooks](#inbound-webhooks) | `token` (required) |
| `email` | Vendors that only send email; see [email](#email-from-vendors) | `from`, `subject`, `processedFolder` |

### Connections

Some sources sign in, and email channels need a mail server to send through. Add these once under `Connections` and refer to them from a source with `"Connection": "my-id"`, or from an email channel with the `mailServer` setting. These are app or service credentials, not a person's login, and one connection can serve several sources. It also works on `json` and `httpprobe` sources.

```json
"Connections": [
  { "Id": "microsoft", "Kind": "entra", "Settings": { "tenantId": "...", "clientId": "...", "clientSecret": "env:ENTRA_SECRET" } }
],
"Sources": [
  { "Name": "Microsoft 365", "Type": "microsoft365", "Url": "https://admin.microsoft.com", "Connection": "microsoft" }
]
```

| Kind | Settings |
|---|---|
| `entra` | `tenantId`, `clientId`, then `clientSecret` or `certificateFile`, optionally `scope` |
| `oauth2` | `tokenUrl`, `clientId`, `clientSecret`, optionally `scope` |
| `bearer` | `token` |
| `apikey` | `key`, optionally `header` (default `X-Api-Key`) |
| `basic` | `username`, `password` |
| `smtp` | A mail server to send email through: `host`, `port` (587), `security`, `from`, then optionally `username` with `password` or `oauthConnection` |
| `imap` | `host`, `port` (993), `security` (`tls`, `starttls` or `none`; port 993 defaults to `tls`, others to `starttls`), `username`, then `password` or `oauthConnection` naming an `entra` or `oauth2` connection |

Secrets go in with `env:NAME` or `file:PATH`. An `entra` connection can use a certificate instead of a client secret: set `certificateFile` to the path of a `.pfx` file, and `certificatePassword` if it has one.

### Inbound webhooks

For a provider that can call you, add a source of type `inbound` with a long random `token`, then give the provider this address. It needs to reach StatusRelay over public HTTPS.

```
https://your-statusrelay/hooks/{source id}/{token}
```

StatusRelay understands Atlassian Statuspage webhooks, Azure Monitor's common alert schema (including Service Health through an Action Group), and a plain JSON format for your own systems: `id`, `title`, `status`, `severity`, `message`, `url` and `components`. A `status` of `resolved` closes the incident. Anything else gets a 400 and is logged. The token stays out of the response, and a wrong one looks the same as a source that doesn't exist.

### Email from vendors

Use a dedicated mailbox and subscribe it to the vendor's updates. Add a connection of kind `imap`, then a source:

```json
{ "Name": "Document360", "Type": "email", "Url": "https://status.document360.com", "Connection": "mailbox", "Settings": { "from": "document360.com", "subject": "status|incident|maintenance" } }
```

The status comes from words in the subject and body (investigating, identified, monitoring, resolved, maintenance). Follow-ups join the same incident through their `References` header, or else a matching subject. Mail that matches is moved to `processedFolder` so it isn't read twice; mail that doesn't stays where it is. New mail is picked up within seconds if the server offers IMAP IDLE; otherwise, and as a fallback, it is checked on the source's normal schedule. Set `idle` to `false` to turn that off.

### Security advisories

Off by default. Turn it on under **Settings → Security advisories**, or in the config file. When on, a **Security advisories** section lists recent high-severity CVEs from NIST NVD and CISA's Known Exploited Vulnerabilities list, and optionally the Microsoft Security Update Guide. This stands on its own: it is not matched against your providers or the products you run.

Under the provider list, a short strip shows the **top three advisories of the last two days**, one line each: CVE number, the product it affects (such as Oracle Java SE), severity and score, and the start of the description. StatusRelay can't tell what is in the news, so it ranks by the closest signals it has: newly added to CISA's actively exploited list first, then Critical ones matching your keywords, then the highest score. The strip is hidden when there's nothing from the last two days.

```json
"Advisories": { "Enabled": true, "Keywords": [ "PHP", "OpenSSL" ], "NvdApiKey": "env:NVD_API_KEY" }
```

| Setting | Default | Meaning |
|---|---|---|
| `IncludeHigh` | `false` | Also show High, not only Critical. Anything actively exploited always shows |
| `Keywords` | none | Plain text matching. Matches are pinned to the top |
| `MaxAgeDays` | `7` | Older ones are hidden and removed. At most 120, the longest NVD allows |
| `VendorScores` | `All` | Whether to use the reporting vendor's score until NVD scores a CVE itself: `All`, `Keywords` (only for keyword matches) or `Off` (wait for NVD) |
| `NvdApiKey` | none | A free key raises NVD's limit from 5 to 50 requests per 30 seconds |
| `IncludeMicrosoft` | `false` | Also read Microsoft's monthly releases |
| `NvdInterval`, `KevInterval` | `02:00:00`, `06:00:00` | How often to check |

A new CVE usually carries only the score given by the vendor that reported it until NVD has analysed it, which can take weeks. With `VendorScores` at `All`, StatusRelay uses that score until NVD's own arrives, so new CVEs show up straight away; that is about ten times as many as NVD's own scores alone (in mid-November 2026, roughly 50 Critical and 260 High a day). `Keywords` uses vendor scores only for CVEs matching a keyword, and `Off` waits for NVD. Each NVD check reads everything published in the window, in pages of 2,000, and keeps only what is shown.

Changing `VendorScores`, `IncludeHigh`, or the keywords while `VendorScores` is `Keywords`, starts a new baseline: the CVEs the change lets in are listed but don't alert or go in the digest, so turning something on doesn't send a backlog.
| `DigestHourUtc` | `8` | When the daily digest goes out |

A channel gets these only if it asks: tick **Security alerts** or **Daily security digest** in its settings, or list `AdvisoryAlert` or `AdvisoryDigest` in `Events`. `AdvisoryAlert` goes out straight away for new actively exploited CVEs and for Critical CVEs matching a keyword. `AdvisoryDigest` is one daily message with everything else. A channel's `Sources` list doesn't affect these. The first read only records what is there, so turning this on sends no backlog.

### Sign-in

Set `StatusRelay:Auth:Mode`. Sign-in settings are read at startup, so changes need a restart, and a mistake in them stops the app from starting rather than leaving it open.

| Mode | Use for | Settings |
|---|---|---|
| `None` (default) | Trusted internal networks | Optional `AdminKey` protects admin actions; the dashboard asks for it |
| `Local` | Small teams with no identity provider | `Users`: `Username`, `PasswordHash`, `Role` (`Viewer` or `Admin`) |
| `Oidc` | Microsoft Entra ID, Okta, Auth0, Google, Keycloak, Authentik and others | `Oidc`: `Authority`, `ClientId`, `ClientSecret`, `Scopes`, `NameClaim`, `RoleClaim`, `AdminRoles`, `AdminUsers`. The redirect address is `/signin-oidc` |
| `ProxyHeader` | Behind oauth2-proxy, Authelia and similar | `TrustedProxies` (required), `Proxy`: `UserHeader`, `RolesHeader`, `AdminRoles`, `AdminUsers` |
| `Windows` | Intranets where people are already signed in to Windows | `Windows`: `AdminUsers`, `AdminGroups`, such as `CONTOSO\\alice` and `CONTOSO\\StatusRelay Admins`. On IIS, turn on Windows Authentication for the site. Without HTTPS, browsers may ask for a password. On Linux it needs a Kerberos keytab |

Create a password hash with this command, which reads the password from standard input:

```bash
dotnet run --project src/StatusRelay.Web -- hash-password
```

Viewers see the dashboard. Only admins can use **Check now**, **Add a provider**, and the notification channels. `AnonymousViewer: true` lets anyone view while admin actions still need sign-in. `AdminKey` works in every mode, through the `X-Admin-Key` header. Login attempts are limited to 10 a minute per address.

Behind a reverse proxy, list its address in `TrustedProxies` so forwarded headers are believed from it and nothing else. Run StatusRelay on HTTPS, or behind a proxy that is, whenever it isn't only reachable from a trusted network.

### Public read-only copy

To put a copy on the internet for anyone to look at, turn on `ReadOnly`:

```json
"StatusRelay": {
  "Auth": {
    "ReadOnly": true,
    "ReadOnlyLink": "https://github.com/you/statusrelay",
    "ReadOnlyDownload": true
  }
}
```

Or as environment variables: `StatusRelay__Auth__ReadOnly=true`, `StatusRelay__Auth__ReadOnlyLink=…` and `StatusRelay__Auth__ReadOnlyDownload=true`.

A read-only copy:

- shows provider status, incident history and security advisories to everyone, with no sign-in;
- refuses every change, even with the admin key or an admin sign-in, and hides **Check now**, **Add a provider**, the settings screen and the sign-in buttons;
- sends nothing, holds no credentials and takes nothing in: notification channels, connections, sources that use a connection, inbound webhooks and email sources are dropped, whether they come from the config file or were saved earlier on the settings screen;
- shows a short panel explaining what a full install also does, with a link to `ReadOnlyLink` if you set one (it must be a full http or https address);
- with `ReadOnlyDownload` on, offers **Download this setup**: a `statusrelay.json` with its providers and security advisory settings, so a visitor can start their own copy with the same list and change it there. It holds no channels, connections, secret-looking settings or `env:`/`file:` references, and user names and passwords are removed from addresses. It does show each provider's address, so leave it off if an address holds a key.

Providers come from `config/statusrelay.json` as usual; edit that file to change them. The NVD API key, if set, stays on the server and is never shown.

### Settings screen

Admins can manage providers, channels, connections and security advisory settings on the dashboard under **Settings**, and add what **Add a provider** finds with one click. Changes apply straight away, with no restart.

- These entries are saved in `managed-config.json` in the data folder, with secrets encrypted using the keys in `data/keys`. Back up both together: without the keys, saved secrets have to be entered again. Anyone who can read `data/keys` can decrypt those secrets, so keep the data folder readable only by the app's user, and in containers on its own volume. To protect the keys themselves, set `StatusRelay:KeyProtection` (below).
- Saved secrets never come back out. They show as asterisks, and leaving them unchanged keeps them. If you change where something connects to, you must type its secrets again, so a secret can't be redirected to another server.
- Entries from a config file are shown but read-only. If a file and the screen use the same id, the file wins.
- Security advisory settings are the exception: once saved on the screen they replace the file's `Advisories` section, until you choose **Use the config file instead**. The NVD key is encrypted like other secrets.
- With `Auth:Mode` `None` and no `AdminKey`, anyone who can reach the page can change these settings. The screen says so. Only run that way on a trusted network.

#### Protecting the encryption keys

By default the keys in `data/keys` are plain files. `StatusRelay:KeyProtection:Mode` encrypts them as well:

| Mode | Where | How |
| --- | --- | --- |
| `None` (default) | Anywhere | Plain files; rely on folder permissions |
| `Dpapi` | Windows | Only the account StatusRelay runs as can read them (for IIS, the app pool identity) |
| `DpapiMachine` | Windows | Any account on this machine can read them, but a copy of the folder on another machine can't |
| `Certificate` | Anywhere, including Docker | Encrypted with a certificate: set `CertificatePath` to a .pfx file with its private key, and `CertificatePassword` (an `env:` or `file:` reference works, such as a Docker secret) |

```json
"StatusRelay": {
  "KeyProtection": { "Mode": "Certificate", "CertificatePath": "/run/secrets/statusrelay-keys.pfx", "CertificatePassword": "file:/run/secrets/statusrelay-keys-password" }
}
```

Keep the certificate somewhere other than the data folder, or it protects nothing. Wrong settings stop StatusRelay from starting. Keys written before protection was turned on stay readable until they are replaced, within 90 days; the log says so at startup. To protect them at once, stop StatusRelay, delete the old `key-*.xml` files, start it again, and re-enter the secrets saved on the settings screen.

### Notification channels

Add channels to `Channels` in `config/statusrelay.json`. Changes are picked up without a restart. The dashboard lists each channel with how delivery is going, any mistake in its settings, and a **Send test** button.

| Type | `Url` | Settings |
|---|---|---|
| `teams` | Workflows webhook address | |
| `slack` | Incoming webhook address. Mattermost and Rocket.Chat webhooks use the same format | |
| `discord` | Webhook address | |
| `ntfy` | Topic address, such as `https://ntfy.sh/my-topic` | `token` (optional) |
| `webhook` | Any address. Sends JSON, or your own `Body` template | `header:NAME` adds a request header; `contentType`; `signingSecret` signs each message (see below) |
| `apprise` | Your Apprise API server, such as `http://apprise:8000` | `key` for a saved configuration, or `urls` for service addresses |
| `email` | Not used | `mailServer` naming an `smtp` connection, and `to` (comma-separated). Optionally `from`, to use another sender than the mail server's. The server settings (`host`, `port`, `from`, `security`, `username`, `password`, `oauthConnection`) can also go on the channel itself, and win over the mail server's. A sign-in is only needed if the server asks for one |
| `googlechat` | Webhook address | |
| `telegram` | Not needed | `botToken`, `chatId` |
| `gotify` | Your server | `token` |
| `matrix` | Your homeserver | `accessToken`, `roomId` |
| `pagerduty` | Not needed | `routingKey`. Updates share one alert, and a resolution closes it |

StatusRelay doesn't deliver email itself: it hands each message to a mail server, such as Microsoft 365, Gmail or your company's relay, which sends it on. The sign-in is for that server, not for the people receiving the alerts:

```json
"Connections": [
  { "Id": "office-mail", "Kind": "smtp", "Settings": { "host": "smtp.example.com", "from": "alerts@example.com", "username": "alerts@example.com", "password": "env:SMTP_PASSWORD" } }
],
"Channels": [
  { "Name": "Ops email", "Type": "email", "Settings": { "mailServer": "office-mail", "to": "ops@example.com, oncall@example.com" } }
]
```

**Keep secrets out of the file.** A webhook address is a secret. Any `Url` or setting can be `env:NAME` to read an environment variable or `file:PATH` to read a file such as a Docker secret. The API and dashboard never show addresses or settings.

**Routing rules**, all optional:

| Setting | Meaning |
|---|---|
| `Sources` | Provider ids or names to relay. Empty means all |
| `Components` | Only events mentioning one of these components; part of the name is enough. Events naming no components are kept |
| `MinimumImpact` | `Maintenance`, `Degraded`, `PartialOutage` or `MajorOutage`. Keeps that severity and worse |
| `Events` | Event types to relay. Defaults to `IncidentOpened`, `IncidentUpdated`, `IncidentResolved`, `SourceFailing`, `SourceRecovered` and `PageChanged`. Also available: `MaintenanceScheduled`, `MaintenanceStarted`, `MaintenanceCompleted`, `ComponentChanged`, `AdvisoryAlert` and `AdvisoryDigest`. The settings screen shows these as checkboxes |
| `QuietHours` | `Start`, `End`, `TimeZone` and `BelowImpact` (default `PartialOutage`). During these hours, anything less severe than `BelowImpact` is held and sent as one summary when they end |
| `Title`, `Body` | Message templates using `{source}`, `{title}`, `{event}`, `{status}`, `{severity}`, `{components}`, `{message}`, `{url}`, `{dashboard}` and `{time}` |

Set `StatusRelay:PublicUrl` to the dashboard's address and messages link to it. When it starts with https, the sign-in cookie is always marked Secure, which matters behind a proxy that handles HTTPS.

Time zones can use either form, such as `Asia/Singapore` or `Singapore Standard Time`, on Windows and on Linux.

**Delivery.** Every message is written to the database before it is sent, so a restart does not lose it and an event is not sent twice to a channel. If a service is down, that channel waits and retries after 1, 2, 4, 8, 16 and 32 minutes, then hourly, keeping messages in order; it gives up after 8 attempts, and anything still waiting after 48 hours is dropped. A reply saying the request itself is wrong (such as 404) is not retried. When one message gets an error reply, the next is tried once: if that one goes through, the service is up and only the failing message waits, so newer alerts aren't held up behind it. A service that asks to be left alone (`Retry-After`) or doesn't answer at all is not tried again until the wait is over.

**Signed webhooks.** Give a `webhook` channel a `signingSecret` and each message carries an `X-StatusRelay-Signature: t=TIME,v1=SIGNATURE` header. `TIME` is Unix seconds, and `SIGNATURE` is the lower-case hex HMAC-SHA256 of `TIME.BODY` (the time, a dot, then the raw request body) using the secret. The receiver should recompute it, compare in constant time, and refuse a time more than about 5 minutes old so a captured message can't be replayed. For example, in Python:

```python
import hmac, hashlib, time
t, v1 = (part.split("=", 1)[1] for part in header.split(","))
expected = hmac.new(secret.encode(), f"{t}.".encode() + body, hashlib.sha256).hexdigest()
ok = hmac.compare_digest(expected, v1) and abs(time.time() - int(t)) < 300
```

For Microsoft 365 and Gmail, which require OAuth, use `oauthConnection`. The default token scope is Microsoft 365's; set `scope` for another provider.

### RSS and Atom settings

| Setting | Default | Meaning |
|---|---|---|
| `lookbackDays` | `7` | Ignore items older than this |
| `activeWindowHours` | `24` | An item with no status word ("investigating", "resolved" and so on) counts as open for this long. Suits feeds such as Azure's that only list current issues |
| `unknownIsActive` | `true` | Set to `false` to ignore items with no status word |

An item with its own `<status>` element, as in Microsoft's feeds, follows that instead: `Available`, `Operational`, `Service restored` and the like mean no incident, and anything else keeps the item open however old it is.

### JSON feed settings

Paths are dot-separated with optional array indexes, for example `data.incidents` or `result.items[0].name`.

| Setting | Default | Meaning |
|---|---|---|
| `itemsPath` | (required) | The array of incidents |
| `idPath` | `id` | Incident id, relative to each item |
| `titlePath` | `title` | Incident title |
| `statusPath` | `status` | Status text, such as `investigating` or `resolved` |
| `closedStatuses` | | Comma-separated statuses that mean all is well, such as `Operational,Available`. Items with these are skipped; for feeds that list every service, working or not |
| `impactPath` | | Impact text, such as `major_outage` |
| `startedPath` | `created_at` | Start time |
| `updatedPath` | `updated_at` | Last update time |
| `messagePath` | | Latest message |
| `urlPath` | | Link to the incident |
| `overallPath` | | Overall status text for the whole service |
| `header:NAME` | | Any request header, for example `header:Authorization` |

Items whose status means resolved or completed are treated as closed.

## API

| Endpoint | Purpose |
|---|---|
| `GET /api/dashboard` | Everything the dashboard shows |
| `GET /api/sources` and `GET /api/sources/{id}` | Sources with their current state; the single-source form includes all components |
| `GET /api/events?limit=100&source=github&from=2026-10-01T00:00:00Z&to=2026-10-31T23:59:59Z&impact=Degraded` | Change history, newest first. All filters are optional; `impact` keeps that severity and worse |
| `POST /api/refresh?source=github` | Check one source, or all, now (admin) |
| `GET /api/channels` | Notification channels and how delivery is going (admin). Never includes addresses or settings |
| `POST /api/channels/{id}/test` | Send a sample message (admin); limited to once per 30 seconds per channel |
| `GET /api/advisories?severity=Critical&keyword=php&from=...&to=...&exploited=true` | Security advisories; all filters optional |
| `GET /api/advisories/top` | The top three advisories of the last two days, as shown under the provider list |
| `GET /api/setup` | A read-only copy's providers as `statusrelay.json`, when `ReadOnlyDownload` is on |
| `GET /api/config/export` | Your setup as YAML, without secrets (admin) |
| `GET /api/admin/config` | Everything the settings screen shows (admin). Secrets are masked |
| `POST /api/admin/{sources,channels,connections}`, `PUT` and `DELETE` with `/{id}` | Add, change or remove (admin) |
| `PUT /api/admin/advisories`, `DELETE /api/admin/advisories` | Save security advisory settings, or go back to the config file's (admin) |
| `GET /metrics` | Prometheus metrics, when turned on |
| `GET /api/me` | Who you are and what you may do |
| `POST /hooks/{id}/{token}` | Receive a provider's webhook; see [inbound webhooks](#inbound-webhooks) |
| `POST /api/detect` with `{ "url": "..." }` | Work out the source type for a status page; returns a config snippet (admin) |
| `GET /health` | Health check for load balancers and container platforms |

The detection helper refuses private and local network addresses, so it cannot be used to probe the server's own network. An address typed without `https://` (such as `status.cloud.microsoft`) is taken to mean `https://`.

Some status pages are built in the browser and don't link to their feeds, so the helper knows them in advance. For Microsoft's status page (`status.cloud.microsoft`, and the old `status.office.com`) it offers a list to choose from, and each can be added in turn:

| Choice | Read through |
|---|---|
| Microsoft 365 | `https://status.cloud.microsoft/api/feed/mac` (RSS) |
| Microsoft 365 consumer apps | `https://status.cloud.microsoft/api/posts/m365Consumer` (JSON, one entry per app; only apps with a problem show) |
| Power Platform | `https://status.cloud.microsoft/api/feed/ppac` (RSS; problems reaching the Power Platform admin center only) |
| Azure | Azure's RSS feed, also found from `azure.status.microsoft` |

A feed that doesn't load is left out of the list. `status.zendesk.com` is built the same way; the helper suggests the `zendesk` type, which reads Zendesk's status API. These show Microsoft's public status; for the health of your own tenant or subscriptions, including Power Platform and Dynamics 365, use the `microsoft365` or `azureservicehealth` type with a connection.

## How it works

```
config ──► Poller ──► Source adapter ──► Snapshot ──► Change detector ──► Events ──► Event sinks
                                                          │                                  │
                                                          ▼                                  ▼
                                                       Store ──► API ──► Dashboard      Delivery log ──► Channels
```

- **Adapters** (`src/StatusRelay.Core/Sources`) turn each platform's format into one model: overall health, components and open incidents.
- **The change detector** compares each snapshot with the previous one. The first check of a new source only records a baseline, so adding a source does not replay its open incidents as new.
- **Event sinks** receive every batch of changes. The notification router is one: it applies each channel's rules and queues messages in the delivery log, which a background worker sends. To add a channel type, implement `INotificationChannel` and register it in `ServiceCollectionExtensions`.
- **The store** (`IStatusStore`) keeps state and history in `statusrelay.db`, a SQLite database in the data folder. If `state.json` and `events.jsonl` from an earlier version are there, they are imported on first start and renamed to `*.imported`.

To use PostgreSQL instead, see [storage](#storage). With SQLite, to back up, stop the app and copy the data folder, or include the `-wal` and `-shm` files beside the database, because recent changes live there until SQLite merges them. Keep the data folder on a local disk: SQLite does not work reliably on network shares.

### Adding a source type

Implement `ISourceAdapter`, register it in `ServiceCollectionExtensions` (or ship it as a [plugin](#plugins)), and add tests with a saved sample of the provider's response in `tests/StatusRelay.Tests/Fixtures`.

## Roadmap

1. **Core** (this release): dashboard, Statuspage, Status.io, incident.io, RSS and JSON adapters.
2. **Notifications** (done): routing rules; email, Microsoft Teams (Workflows), Slack, Discord, ntfy, generic webhook and Apprise.
3. **Sign-in and connections** (done): optional OpenID Connect, local accounts or proxy-header sign-in; stored credentials for Microsoft 365 service health, Azure Service Health, Azure DevOps and Zendesk.
4. **More inputs** (done): email subscriptions over IMAP, inbound webhooks, HTTP checks and page-change detection.
5. **Security advisories** (done): NVD, CISA Known Exploited Vulnerabilities and Microsoft security updates.
6. **Release:** plugins, YAML import and export, and PostgreSQL storage are done. Published container images and version 1.0 are not.

## Contributing

Issues and pull requests are welcome. Please include tests for new adapters, using a saved sample of the provider's real response.

[docs/architecture.md](docs/architecture.md) explains how the code fits together: the polling pipeline, storage, notifications, security, how to add a source or channel type, and points already decided against. Open work is tracked in GitHub Issues.

## Licence

[MIT](LICENSE)
