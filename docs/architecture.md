# StatusRelay – Technical Architecture

How StatusRelay is built, for anyone changing it. Brought up to date on 14 Nov 2026; the [README](../README.md) covers installing and configuring it.

## Overview

StatusRelay is one ASP.NET Core process that polls vendor status pages, turns what changed into events, stores state and history in a SQL database, and relays events to notification channels. It is self-hosted, MIT-licensed, and has no external dependencies beyond the database it is pointed at (SQLite by default, so it runs with no setup).

**Design goals that shape the code**

- **One small process.** No queue, cache or worker tier. Background work runs as `BackgroundService`s inside the web host.
- **Few packages.** Only the shared .NET framework plus Microsoft.Data.Sqlite, Npgsql, Microsoft.Data.SqlClient (no EF Core), the OpenIdConnect and Negotiate auth packages, MailKit, YamlDotNet and AngleSharp. Each is there because a design feature needs it.
- **Config-first, screen-second.** Everything can live in `config/statusrelay.json`, reloaded without restart. The admin screen adds entries on top through the options system, so the rest of the code can't tell where an entry came from.
- **Provider text is untrusted.** Vendor titles and messages are escaped per channel format and only ever set as `textContent` in the browser.
- **No build step for the UI.** Plain HTML, CSS and JavaScript served from `wwwroot`.

**Tech stack**

| Layer | Choice |
| --- | --- |
| Runtime | .NET 10, C# latest, nullable on |
| Web | ASP.NET Core minimal APIs |
| Storage | ADO.NET over SQLite, PostgreSQL or SQL Server |
| Mail | MailKit (SMTP out, IMAP in, IDLE) |
| HTML parsing | AngleSharp (page-change CSS selector) |
| Config import/export | YamlDotNet |
| UI | Vanilla JS, no framework, no bundler |
| Tests | xUnit, `WebApplicationFactory`, Playwright with headless Chromium, Docker services in CI |
| Packaging | Docker image to GitHub Container Registry; IIS guide |

**Repository layout**

| Path | What lives there |
| --- | --- |
| `src/StatusRelay.Core/Model` | `Snapshot`, `Incident`, `Component`, `StatusEvent`, `SourceState`, health levels |
| `src/StatusRelay.Core/Configuration` | Options classes, `ManagedConfig` (admin screen store), YAML import/export, secret references |
| `src/StatusRelay.Core/Sources` | `ISourceAdapter` and every adapter, auto-detect, connections and auth, email reading and IDLE, inbound webhooks |
| `src/StatusRelay.Core/Polling` | `PollingService` (the loop) and `ChangeDetector` (snapshot diff into events) |
| `src/StatusRelay.Core/Storage` | `IStatusStore`, `INotificationLog`, shared `SqlStatusStore` and its three dialects |
| `src/StatusRelay.Core/Notifications` | Routing rules, `NotificationDispatcher` (delivery log, retries, quiet hours), `MessageRenderer`, every channel |
| `src/StatusRelay.Core/Advisories` | NVD, CISA KEV and Microsoft feeds; `AdvisoryService` |
| `src/StatusRelay.Web` | Host and JSON API (`Program.cs`), `Auth.cs`, `AdminApi.cs`, view models |
| `src/StatusRelay.Web/wwwroot` | `index.html`, `app.js` (dashboard), `settings.js` (admin screen), `help.js`, `app.css` |
| `tests/StatusRelay.Tests` | xUnit and Playwright tests; saved provider responses in `Fixtures/` |

The codebase is about 7,700 lines of C# in `src`, 1,200 lines of JavaScript in the page and 4,900 lines of tests (nearly 400 tests, as of 14 Nov 2026).

```mermaid
flowchart TB
    subgraph inputs["Feeds the pipeline"]
        direction LR
        cfg["config/statusrelay.json<br/>+ settings screen<br/>(ManagedConfig)"]
        push["Inbound webhooks<br/>IMAP email + IDLE"]
        adv["Security feeds<br/>NVD, CISA KEV, Microsoft"]
    end

    providers(["Provider status pages and APIs"])
    poller["PollingService<br/>+ source adapters"]
    detect["ChangeDetector<br/>snapshot diff → events"]
    store[("SqlStatusStore<br/>SQLite, PostgreSQL or SQL Server")]
    router["NotificationRouter<br/>rules, quiet hours"]
    log[("Delivery log<br/>notifications table")]
    dispatch["NotificationDispatcher<br/>retries, digests"]
    channels(["Teams, Slack, email, PagerDuty, webhook …"])

    subgraph web["Reads from the pipeline"]
        direction LR
        api["JSON API /api"]
        page["Dashboard and settings screen"]
        health["/health and /metrics"]
    end

    providers --> poller --> detect --> store --> router --> log --> dispatch --> channels
    cfg -.-> poller
    cfg -.-> router
    push --> detect
    adv --> store
    adv --> router
    store --> api --> page
    store --> health
```

The middle column is the only path an alert takes: the poller reads a provider, the detector compares snapshots, the store saves the event, and the router and delivery log turn it into messages. Everything at the sides either feeds that path (config, push triggers, advisories) or reads from it (the web API and dashboard).

## Startup and configuration

Everything is bound to one options class, `StatusRelayOptions`, read live through `IOptionsMonitor`, so a config edit or a settings-screen save takes effect on the next poll with no restart.

**Startup sequence (`Program.cs`)**

1. `hash-password` argument → prints a password hash for Local sign-in and exits.
2. Configuration sources are layered, later wins: `appsettings.json` → `config/statusrelay.json` (reload on change) → `config/statusrelay.yaml` (reload on change) → environment variables (`StatusRelay__Sources__0__Name`, …).
3. `AddStatusRelay()` registers everything in Core (below).
4. `PluginLoader` scans `plugins/` for DLLs and registers any exported `ISourceAdapter` or `INotificationChannel`. A bad plugin is logged, never fatal.
5. `AddStatusRelayAuth()` validates sign-in settings. Bad settings throw and stop startup; there is no fallback to open access.
6. Health check `poller`, JSON options (enums as strings, nulls omitted).
7. Middleware: security headers (see Browser protections under Security) → auth → static files (`Cache-Control: no-cache`, so upgrades are picked up) → `/health` → auth endpoints → `/metrics` → the `/api` group (requires the View policy) → `/hooks/{id}/{token}` (inbound webhooks).

**What `AddStatusRelay()` registers**

| Registration | Lifetime | Notes |
| --- | --- | --- |
| `StatusRelayOptions` | options | Bound from the `StatusRelay` section |
| `ManagedConfig` | singleton | Also registered as `IPostConfigureOptions` and `IOptionsChangeTokenSource` |
| Named `HttpClient`s: one for adapters, and one for the "Add a provider" helper that only connects to public addresses | factory | Timeout, User-Agent, decompression, 5 redirects, `ConditionalRequestHandler` in the pipeline |
| Every `ISourceAdapter` | singleton | Polling picks one by `Type` |
| `SqlStatusStore` | singleton | Chosen by `Database:Provider`; also exposed as `IStatusStore`, `INotificationLog`, `IAdvisoryStore` |
| `IStatusEventSink` × 2 | singleton | `LoggingEventSink`, `NotificationRouter` |
| Every `INotificationChannel` | singleton | Plus `ChannelRegistry` |
| `NotificationDispatcher` | hosted | Sends from the delivery log |
| `AdvisoryService` | hosted | Security feeds |
| `EmailIdleService` | hosted | IMAP IDLE watchers |
| `PollingService` | hosted | The main loop |

**Key options**

| Option | Default | Meaning |
| --- | --- | --- |
| `DataPath` | `data` | SQLite file, data-protection keys, `managed-config.json` |
| `DefaultPollInterval` | 5 min | Per source unless it sets `PollInterval` |
| `MinimumPollInterval` | 1 min | Floor, to be polite to providers |
| `MaxConcurrentPolls` | 4 | Parallel polls |
| `RequestTimeout` | 30 s | Per HTTP request |
| `MaxEvents` | 5000 | History is trimmed to this |
| `PublicUrl` | none | Notifications link back to the dashboard when set |
| `Database:Provider` | `sqlite` | `sqlite`, `postgres` or `sqlserver` |

**Managed config: how the settings screen fits in**

`ManagedConfig` keeps what the admin screen saved in `data/managed-config.json`: sources, channels, connections and advisory settings. As an `IPostConfigureOptions`, it runs after the config files are bound and adds its entries to the lists. An id that already exists in a file wins, and that entry is read-only on the screen. Advisory settings are the exception: once saved, they replace the file's section.

Saving works like this:

1. Wait for the save gate (a `SemaphoreSlim`), so saves run one at a time without holding a thread. Apply the change to a copy, encrypt secrets, write to `managed-config.json.tmp`, then atomically replace the file (retried up to 20 times, 50 ms apart, on Windows, where antivirus can hold the file briefly). Readers keep the old document until the new file is on disk.
2. Bump a version counter and fire the change token, so `IOptionsMonitor` rebuilds.
3. Wait, asynchronously, until `CurrentValue.ManagedVersion` reaches the saved version, re-signalling every 10 ms (up to 2 s). This closes a race where another thread was building options from the old document at the moment of saving. `UpdateAsync` returns only once the new settings are in use, so the admin API's reply reflects them.

Secrets in setting names that look secret (password, token, key, url and so on) are encrypted with ASP.NET Core Data Protection as `enc:…`. Keys live in `data/keys`. `env:NAME` and `file:PATH` references are never encrypted, since they hold no secret. A value that can no longer be decrypted becomes a clear problem on the channel rather than a crash.

**Secret references everywhere.** Any setting can be `env:NAME` (environment variable) or `file:PATH` (for example a Docker secret). `SecretValue.Resolve` reads them at the moment of use, so they are never written to disk or returned by the API.

## Sources and adapters

Every kind of source is an `ISourceAdapter` that turns one provider's format into the same normalised `SourceSnapshot`. Nothing downstream of an adapter knows which provider a snapshot came from.

```csharp
public interface ISourceAdapter
{
    string Type { get; }   // the value used in config, e.g. "statuspage"
    Task<SourceSnapshot> FetchAsync(SourceDefinition source, CancellationToken ct);
}
```

An adapter throws `SourceFormatException` when the provider answers but the content can't be understood. The poller treats that, HTTP errors and timeouts the same way: the source is marked as failing (see Polling).

**The normalised model (`Model/`)**

| Type | Holds |
| --- | --- |
| `SourceSnapshot` | `Overall` health, `Description`, `Components`, open `Incidents`, and `PageText` for page-change sources |
| `ComponentState` | `Name`, optional `Group`, `Health`; `FullName` = "Group / Name" |
| `IncidentInfo` | `ExternalId` (stable across polls), `Title`, `State`, `Impact`, start/update/scheduled times, `LatestMessage`, `Url`, `AffectedComponents`, `Updates` newest first |
| `ServiceHealth` | Unknown < Operational < Maintenance < Degraded < PartialOutage < MajorOutage. Ordered, so the worst of several is the maximum |
| `IncidentState` | Investigating, Identified, Monitoring, Resolved, MaintenanceScheduled, MaintenanceInProgress, MaintenanceCompleted |

Snapshots only carry open incidents and current or upcoming maintenance. A resolved incident shows up as an incident that disappeared, or one whose state moved to Resolved, and change detection turns that into an event.

**Adapters**

| Type | Reads | Notes |
| --- | --- | --- |
| `statuspage` | `/api/v2/summary.json` | Atlassian Statuspage (GitHub, Cloudflare, Twilio, Grafana, Atlassian) |
| `statusio` | `api.status.io/1.0/status/{pageId}` | Page id from settings or scraped from the page; codes 100 to 600 mapped to health |
| `incidentio` | Widget API JSON, else `/history.rss` | `widgetUrl` adds components; without it, falls back to RSS |
| `adminlabs` | `/status/api/id/{pageId}` | AdminLabs pages (Document360), which have no feed. Page id from settings or the page's own links; groups become "Region / Part". Open incidents are read from every list whose name contains "incident" and maintenance from lists containing "maintenance", since no open one has been seen yet |
| `rss` | RSS 2.0 or Atom | State taken from the first status keyword in each item; `activeWindowHours` for feeds with no keywords. An item's own `<status>` element (Microsoft's feeds) wins: `Available` and the like close it, anything else keeps it open regardless of age |
| `json` | Any JSON | Field mapping with simple paths (`itemsPath`, `titlePath`, …); `closedStatuses` skips items of feeds that list every service; can sign in through a connection |
| `azuredevops`, `zendesk` | Vendor APIs | Public endpoints |
| `microsoft365` | Microsoft Graph service health | Needs an `entra` connection |
| `azureservicehealth` | Azure Resource Graph | Needs an `entra` connection and subscription ids |
| `httpprobe` | Any URL | Up or down from status code and optional `contains` text |
| `pagechange` | Any HTML page | Visible text, optionally limited by a CSS selector (AngleSharp) or start/end markers; a change raises `PageChanged` |
| `email` | An IMAP mailbox | See Email in and out |
| `inbound` | Webhooks posted to `/hooks/{id}/{token}` | Not polled; the posted payload is applied as a snapshot |
| `auto` | Any status page URL | Resolved through auto-detect at poll time, then cached |

**Shared HTTP behaviour.** All adapters use one named `HttpClient` with the configured timeout and User-Agent, automatic decompression, at most 5 redirects, and `ConditionalRequestHandler` in the pipeline. That handler remembers each URL's `ETag` and `Last-Modified` in `ResponseCache` and sends `If-None-Match` / `If-Modified-Since`. A `304 Not Modified` is answered from the cached body, so the adapter code stays simple while providers serve far less data. A response larger than `MaxResponseMegabytes` (default 32) fails, so a huge or broken page can't use up the server's memory.

**Auto-detect (`SourceTypeDetector`).** Used by the "Add a provider" form and by `auto` sources:

1. Add `https://` to an address typed without a scheme (`NormaliseUrl`, helper only), then reject anything that isn't plain http(s) or whose typed address is private or local. When the helper asks (`/api/detect`), every request after that also goes through a client that checks the real address of each connection, redirects and linked feeds included (see Outbound requests under Security). `auto` sources from the config use the normal client, since they may be internal on purpose.
2. A known page (`KnownPages`) → its feeds, each checked in parallel; those that load are offered. These are pages built in the browser, whose feeds only appear in their scripts. Microsoft's page (`status.cloud.microsoft`, old `status.office.com` and `status.office365.com`) offers Microsoft 365 (`/api/feed/mac`, RSS), Microsoft 365 consumer apps (`/api/posts/m365Consumer`, `json` with `closedStatuses`), Power Platform (`/api/feed/ppac`, RSS) and Azure. Azure's page (`azure.status.microsoft`, `status.azure.com`) has only its own feed. `status.zendesk.com` → `zendesk`, checked through `/api/incidents/active`. With more than one, the result carries `Choices` (each with its own config), the first being the one the result describes, and the page shows them as a list. If none load, detection carries on as for any other page. The list needs updating by hand when Microsoft changes a feed address.
3. Try `{base}/api/v2/summary.json` → Statuspage.
4. Otherwise load the page. If it redirected to a known page (the admin portal's service status link does), use step 2's feed. Otherwise: an RSS/Atom body → `rss`; a Status.io page id in the HTML → `statusio`; "incident.io" in the HTML → `incidentio`; an AdminLabs page id in the HTML whose `/status/api/id/{pageId}` answers → `adminlabs`; a `<link rel=alternate>` feed → `rss` on that feed.
5. Nothing found → suggest `json` mapping or `pagechange`.

**Connections (`ConnectionAuthenticator`).** Credentials live once under `Connections` and are referenced by id. `ApplyAsync` adds them to an outgoing request:

| Kind | What it adds |
| --- | --- |
| `bearer` | `Authorization: Bearer <token>` |
| `apikey` | The key in a header (default `X-Api-Key`) |
| `basic` | `Authorization: Basic …` |
| `entra` | Client-credentials token from Microsoft Entra, by client secret or by certificate (a signed JWT assertion) |
| `oauth2` | Client-credentials token from any token endpoint |
| `imap` | Mailbox to read vendor email from (not HTTP) |
| `smtp` | Mail server to send email through (not HTTP) |

Tokens are cached until shortly before they expire. `GetAccessTokenAsync` hands out the same tokens to non-HTTP protocols, so IMAP and SMTP can sign in to Microsoft 365 and Gmail with OAuth (SASL XOAUTH2). Error messages say what failed but never quote a secret.

## Polling and change detection

`PollingService` wakes every 10 seconds (or at once when something calls `RequestRefresh`), polls whichever sources are due, compares each new snapshot with the stored one, saves it, and publishes the events. `ChangeDetector` is a pure function, which is why most of the behaviour is covered by fast unit tests.

**The loop (`PollingService`)**

1. **Wait for the database.** `InitializeAsync` creates or upgrades the schema. If the database server isn't up yet, it retries every 5 s while `/health` reports unhealthy.
2. **Each tick:** read `EnabledSources` from the current options (enabled, has a URL, first of any duplicate id). Remove stored state for sources no longer configured. Skip `inbound` sources, which are pushed, not polled.
3. **Pick due sources.** Each source has a next-due time. New sources are staggered 2 s apart so a fresh start doesn't hit every provider at once. A source already running is skipped.
4. **Poll in parallel**, at most `MaxConcurrentPolls` (default 4) at a time.

**One poll (`PollAsync`)**

1. Interval = the source's `PollInterval`, else `DefaultPollInterval`, never below `MinimumPollInterval`. The next-due time is set before fetching.
2. Resolve the adapter. For `auto` sources the detection result is cached per id and URL, and applied to a copy of the definition (it may swap the URL for the feed a page links to). The configured definition is never changed.
3. Fetch with a timeout of twice `RequestTimeout`. Adapters apply the source's component filter (`AdapterSupport`), so filtered-out components never reach the snapshot. Incidents that name no components are kept, since they may affect anything.
4. Compare with the previous snapshot, then save the new `SourceState` (snapshot, last checked and last success times, the first-seen time per incident).
5. If the source had been failing, add a `SourceRecovered` event.
6. Publish: append events to history, then hand them to every `IStatusEventSink` (logging, and the notification router). A failing sink is logged and doesn't stop the others.

**Failures and back-off.** Any exception marks the poll as failed, stores the error text and counts consecutive failures. `IsFailing` means 3 or more in a row. Exactly at the third failure a `SourceFailing` event is raised once, so a flaky provider doesn't page anyone on one blip.

| Consecutive failures | Next try after |
| --- | --- |
| 1 | min(interval, 30 s) |
| 2 | min(interval, 60 s) |
| 3 and up | interval × 2^(failures − 3), capped at 1 hour (or the interval, if longer) |

**Pushed sources.** Inbound webhooks and similar call `ApplyPushAsync`, which reads, compares and saves through the store's `UpdateSourceAsync`, so pushes for one source are applied one at a time even across copies (see Storage). Unlike a poll, the very first push raises events: a pushed message is news, not a baseline.

**Change detection (`ChangeDetector.Compare`)**

The first successful poll of a source records a baseline and raises nothing, so adding a source never floods channels with incidents that were already open. After that, incidents are matched by `ExternalId`:

| What changed | Event |
| --- | --- |
| New incident, state MaintenanceScheduled | `MaintenanceScheduled` |
| New incident, state MaintenanceInProgress | `MaintenanceStarted` |
| Any other new incident | `IncidentOpened` |
| Scheduled → in progress | `MaintenanceStarted` |
| Any other state change (including to Resolved) | `IncidentUpdated` |
| Same state, newer `UpdatedAt` or a different latest message | `IncidentUpdated` |
| Incident gone from the list | `IncidentResolved`, or `MaintenanceCompleted` for maintenance |
| A component's health changed (neither side Unknown) | `ComponentChanged`, one per component; more than 5 in one poll become a single summary event |
| Page-change text differs | `PageChanged`, with the new text around the first difference (up to 300 characters) |
| 3rd failure in a row / first success after failing | `SourceFailing` / `SourceRecovered` |
| Security feeds | `AdvisoryAlert`, `AdvisoryDigest` (raised by `AdvisoryService`, not here) |

Each `StatusEvent` carries the source id and name, kind, incident id, title, state, impact, message, link and affected components. Events are both the dashboard's history and the input to notifications.

The stored snapshot keeps each incident's updates newest first and limited in number, so one long-running incident can't bloat the stored state.

## Storage

One abstract class, `SqlStatusStore`, holds all the storage logic in plain ADO.NET and implements three interfaces. The SQLite, PostgreSQL and SQL Server subclasses only create tables and supply the few bits of SQL that differ, so every query is written once and must run on all three.

**Interfaces**

| Interface | Used by | Purpose |
| --- | --- | --- |
| `IStatusStore` | Poller, API | Source state (get, save, remove unconfigured) and event history (append, filtered read) |
| `INotificationLog` | Dispatcher | One row per event per channel: enqueue (idempotent), get due, mark sent / failed / postponed, expire, prune, per-channel summary |
| `IAdvisoryStore` | Advisory service, API | Advisories (merge by CVE id), digest queue, prune |

**Tables**

| Table | Key | Columns that are filtered on | Payload |
| --- | --- | --- | --- |
| `sources` | `source_id` | — | `state_json`: the whole `SourceState` (snapshot, times, errors, failure count, first-seen map) |
| `events` | `id` | `at_ms`, `source_id`, `impact`, plus an insert-order column | `event_json` |
| `notifications` | `event_id` + `channel_id` | `status`, `is_digest`, `not_before_ms`, `attempts`, `last_error`, `finished_ms` | — |
| `advisories` | `cve_id` | `published_ms`, `severity`, `exploited`, `highlighted`, `digested` | `advisory_json` |
| `settings` | `"key"` | — | Small values such as when the last digest went out |

The pattern is a JSON document per row for what is only read whole, with real columns only for what queries filter or sort on. That keeps schema changes rare: adding a field to `SourceState` or `StatusEvent` needs no migration. Ids are stored lower-case so lookups ignore case on every database. Times are Unix milliseconds.

**What each dialect supplies**

| Hook | SQLite | PostgreSQL | SQL Server |
| --- | --- | --- | --- |
| Connection | `Microsoft.Data.Sqlite`, file in `DataPath`, WAL journal | Npgsql | Microsoft.Data.SqlClient |
| Schema version | `PRAGMA user_version` | `statusrelay_schema` table | `statusrelay_schema` table |
| Setup lock (several instances starting together) | single file | `pg_advisory_xact_lock` | `sp_getapplock` |
| `UpsertSql` / `InsertIgnoreSql` | `ON CONFLICT … DO UPDATE / DO NOTHING` | same | `MERGE … WITH (HOLDLOCK)` |
| `LimitSql` / `SkipSql` | `LIMIT n` / `LIMIT max OFFSET n` | same | `OFFSET 0 ROWS FETCH NEXT n ROWS ONLY` / `OFFSET n ROWS` |
| Advisory description from JSON | `json_extract` | `->>` | `JSON_VALUE` |
| Insert order | `rowid` | seq BIGSERIAL | `seq BIGINT IDENTITY` |

**Behaviour worth knowing**

- Writes go through one `SemaphoreSlim`, which keeps SQLite free of lock contention and costs nothing on the server databases at this volume. Each write moves `WriteCount` on, which the dashboard cache uses to notice changes.
- Tables are created on first use, not only at startup, because API requests can arrive before the poller has started.
- History is trimmed to `MaxEvents` (at least 100) after each append, keeping the newest.
- `EnqueueAsync` uses insert-ignore on (event, channel), which is what makes a notification impossible to send twice, even across restarts.
- On first start, old `state.json` and `events.jsonl` files from early versions are imported into SQLite.
- The SQL Server provider needs ICU, so the app doesn't use invariant globalization mode. A side effect: both IANA and Windows time zone names work everywhere.

**Several copies can share a database.** Every schema check refuses a database created by a newer version, and the setup locks make simultaneous startups safe. While running, `InstanceLease` lets only one copy poll, check advisories and send. It holds the `active-instance` row in `settings` (a 15-digit zero-padded expiry, then `|` and the holder's id) for 30 s, renewed every 10 s from the dispatcher's 5 s loop. One `UPDATE … WHERE value < @now OR value LIKE '%|' + holder` takes the lease only if it has run out or is already ours, the same SQL on all three databases. "Now" is read from the database server's clock (`ClockSql`: `julianday` on SQLite, `clock_timestamp()` on PostgreSQL, `SYSUTCDATETIME()` on SQL Server) in the same transaction, so copies on machines whose clocks disagree still agree on when a lease runs out. Tests pass a fixed time instead. Other copies stay on standby, serving the dashboard and API, and take over within about 30 s.

Inbound webhooks are the exception: any copy accepts them. Each push goes through `UpdateSourceAsync`, which reads the source, compares and saves in one transaction while holding a lock named for that source (`SourceLockSql`: `pg_advisory_xact_lock(hashtext(…))` on PostgreSQL, `sp_getapplock` on SQL Server; SQLite's `BEGIN IMMEDIATE` already shuts out other writers). So two pushes arriving at different copies at once are applied one after the other, and the second starts from the first one's result.

## Notifications

Notifications are a two-stage pipeline joined by a table. `NotificationRouter` decides which channels get each event and writes one row per event per channel into the delivery log. `NotificationDispatcher` works through that log in the background. Because the queue is in the database, nothing is sent twice and pending retries survive a restart.

**Stage 1: routing (`NotificationRouter`, an `IStatusEventSink`)**

For every usable channel (enabled, and `ChannelRegistry.FindProblem` returns nothing), each event passes `NotificationRules.Matches` in this order:

1. **Event kind.** The channel's `Events` list, or the default set: `IncidentOpened`, `IncidentUpdated`, `IncidentResolved`, `SourceFailing`, `SourceRecovered`, `PageChanged`. Maintenance, component changes and advisories only go to channels that list them.
2. **Advisories stop here and match.** A provider list is about status pages, so it doesn't apply to `AdvisoryAlert` / `AdvisoryDigest`.
3. **Providers.** If `Sources` is set, the event's source id or name must be in it.
4. **Kinds with no severity** (source failing/recovered, page changed) match here, so severity and component filters can't hide them.
5. **Lowest severity.** `MinimumImpact` drops anything less serious.
6. **Components.** If set, at least one affected component must contain one of the filter words. Events naming no components are kept.

Then `HoldUntil` checks **quiet hours**: inside the window (start and end in the channel's time zone, IANA or Windows name, may cross midnight), events below `BelowImpact` (default PartialOutage) are queued with `NotBefore` = the end of the window and marked as digest items. Urgent ones go now.

**Stage 2: delivery (`NotificationDispatcher`, every 5 s)**

1. Expire anything queued more than 48 hours ago (long enough for a whole quiet period). Hourly, prune finished rows older than 30 days.
2. For each usable channel that isn't still busy with its last round, start a round of its own and don't wait for it, then read its due rows oldest first. A slow or hanging service delays only its own messages; the 5 s loop carries on for every other channel. On shutdown the loop waits for rounds in progress.
3. Send up to 20 normal messages, 1 s apart, each rendered by `MessageRenderer.Render`. Then send all due digest items as **one** summary message (`RenderDigest`).
4. On success, mark sent. On failure:

| Failure | What happens |
| --- | --- |
| `NotificationException` with `Permanent` (rejected address, bad sign-in) | Mark this message failed; carry on with the next |
| 8th attempt | Mark failed; stop this channel for this tick |
| An error reply (`NotificationException` with no `Retry-After`) | Try the next message once. If it goes through, the service is up and the failing message is the problem: only it waits. If that fails too, the service is down: postpone both and every queued message for the channel until the retry time, so order is kept |
| A timeout, a refused connection, or `Retry-After` | Hold the whole channel without probing: the service is unreachable or asked to be left alone |
| Either, from the 3rd failed attempt (`HoldChannelAttempts`) | Only this message waits, so a message that keeps failing can't hold the channel forever; if the service is really down, the next one fails too and holds it again |

Retries come after 1, 2, 4, 8, 16, 32 min, then hourly, or the service's own `Retry-After`.

One channel being down delays only its own messages. Stored errors go through `SafeError`, which never quotes a webhook address (those are secrets). The dashboard's "Send test" uses `SendTestAsync`, limited to once per 30 s per channel.

**Rendering (`MessageRenderer`)**

A `NotificationMessage` has a title, body, links (vendor page and dashboard, http/https only), an "is good news" flag (resolved, completed, readable again) and the events behind it. Channels format it for their service. Optional per-channel `Title` and `Body` templates can use `{source}`, `{title}`, `{event}`, `{status}`, `{severity}`, `{components}`, `{message}`, `{url}`, `{dashboard}`, `{time}`. Placeholders are replaced in one pass, so provider text containing "{title}" stays literal, and unknown placeholders stay visible as typing mistakes.

**Channels**

```csharp
public interface INotificationChannel
{
    string Type { get; }
    string? FindProblem(ChannelDefinition channel);  // plain-words problem, or null
    Task SendAsync(ChannelDefinition channel, NotificationMessage message, CancellationToken ct);
}
```

| Type | Sends | Escaping of provider text |
| --- | --- | --- |
| `teams` | Adaptive Card to a Workflows webhook | Markdown neutralised so text can't make links |
| `slack` | Incoming webhook (also Mattermost, Rocket.Chat) | Slack's `&`, `<`, `>` escaping, so no `<!channel>` |
| `discord` | Embed | Mentions turned off |
| `googlechat` | Incoming webhook | `<users/all>` can't be written |
| `telegram` | Bot API, plain text | No formatting, no links |
| `matrix` | Room message via homeserver | Mentions turned off |
| `ntfy`, `gotify` | Push | Plain text |
| `pagerduty` | Events API v2 | One alert per incident; resolution closes it |
| `webhook` | Any URL, JSON or your own body template, extra headers; with `signingSecret`, an `X-StatusRelay-Signature: t=…,v1=…` header (HMAC-SHA256 of `time.body`) | JSON-escaped when the content type is JSON |
| `apprise` | Apprise API server (100+ services) | — |
| `email` | SMTP via MailKit, plain text | Plain text; subject line breaks removed |

All HTTP channels share `HttpChannel`, which treats 4xx replies as permanent failures (except 408 and 429), honours `Retry-After` on 429 and 503, and names only the status code in errors.

## Email in and out

Email goes both ways through MailKit. In: vendor mail is read from an IMAP mailbox and turned into incidents, with IMAP IDLE so it is picked up within about a second. Out: the email channel hands messages to an SMTP mail server, which delivers them. StatusRelay never delivers mail itself.

**Reading vendor mail (`EmailAdapter` + `ImapMailboxReader`)**

An `email` source names an `imap` connection. Each poll:

1. `ImapMailboxReader.ReadAsync` connects (port 993 defaults to TLS, others to STARTTLS), signs in with a password or an OAuth token (XOAUTH2 via an `entra` or `oauth2` connection), and returns up to 100 messages from the inbox, oldest first. It fetches only each message's envelope, references and body structure, then downloads just the plain-text part (or the HTML part if there is none) and decodes it itself, so attachments are never downloaded.
2. Mail is filtered by `from` (comma-separated, part of an address is enough) and an optional `subject` regex. The regex runs with `RegexOptions.NonBacktracking`, so matching time grows only with the subject's length and a crafted subject can't slow the poller; a pattern with lookarounds or backreferences falls back to normal matching. Both keep a 1 s timeout.
3. `Apply` folds each message into the previous snapshot:
   - **State:** the first status word in the subject, else in the body (`StatusText.FirstStateIn`). Resolved or completed removes the incident.
   - **Thread identity:** the first `References` header (the original message), else a "thread key": the subject with `Re:` / `Fwd:` and status words removed. So `[Investigating] Slow search` and `[Resolved] Slow search` land on the same incident.
   - **Impact:** "major outage" → MajorOutage, "outage" → PartialOutage, otherwise Degraded; maintenance words → Maintenance.
4. Only after the snapshot is built, matching mail is moved to the processed folder (default "StatusRelay"), so nothing is read twice. Mail no rule matches stays in the inbox for a person to look at.

The snapshot then goes through normal change detection, so email incidents raise the same events as any status page.

**Instant pickup (`EmailIdleService`)**

A hosted service that keeps one IMAP IDLE connection per email source (unless the source sets `idle` to `false`). It doesn't read mail; it only nudges the poller.

1. Every 30 s it compares the wanted sources (keyed by source id and connection) with the running watchers, stopping and starting as needed.
2. A watcher connects, checks the server offers IDLE (if not, it logs and leaves the source to normal polling), opens the inbox read-only and idles.
3. Any change to the message count calls `PollingService.RequestRefresh(sourceId)`. Any change, not only a rise: a poll moving mail out while new mail arrives can leave the count the same.
4. IDLE is renewed every 9 minutes, well before servers drop idle connections at 30. Errors back off from 30 s up to 5 min.

Measured against a real server: both an "Investigating" and a follow-up "Resolved" mail were picked up in about 1.2 s, with a 30-minute poll interval.

**Sending (`EmailChannel`)**

An email channel usually names a mail server with `mailServer` (an `smtp` connection holding host, port, encryption, from address and optional sign-in) and lists recipients in `to`. Settings are looked up on the channel first, then on the mail server, so a channel can override the from address. Older channels with the server settings on the channel itself still work.

`SendAsync` builds a plain-text MIME message (subject line breaks removed, links spelled out), connects with a 30 s timeout (465 defaults to TLS, otherwise STARTTLS), signs in only if a username is set (password, or OAuth through `oauthConnection`), and sends. A refused sign-in is a permanent failure; SMTP 5xx replies are permanent, 4xx are retried; connection, TLS and timeout errors are retried.

Real SMTP and IMAP, including the mail-server connection path, are tested against GreenMail in CI.

## Security advisories

`AdvisoryService` reads three public vulnerability feeds into the `advisories` table and raises two kinds of event through the normal notification pipeline: an instant `AdvisoryAlert` for what is worth interrupting someone for, and one daily `AdvisoryDigest` for the rest. The feed stands alone: it isn't matched against your providers or the products you run. It is off unless turned on, because it reaches out to public services.

**Feeds (`AdvisoryFeeds`)**

| Feed | Endpoint | Interval | What it adds |
| --- | --- | --- | --- |
| NIST NVD CVE API 2.0 | `services.nvd.nist.gov/rest/json/cves/2.0`, everything in the publish-date window, pages of 2,000; severity is judged here, not with NVD's `cvssV3Severity` filter, which only matches NVD's own score and so missed CVEs still "Undergoing Analysis" and CVSS 4.0-only ones | 2 h | Description, score, severity, references. The score is NVD's own (Primary) when there is one, otherwise the reporting vendor's (Secondary); CVSS 3.1, then 3.0, then 4.0. An optional API key raises the rate limit |
| CISA KEV | `known_exploited_vulnerabilities.json` | 6 h | "Actively exploited" flag and the date it was added. Only recent additions are read |
| Microsoft Security Update Guide | CVRF v3 API, current month (or last month's until this month's is out) | 6 h | Microsoft fixes; optional |

The `Parse` methods are separate from the HTTP calls so saved samples test them.

**Each run (once a minute, if enabled)**

1. Poll any feed whose interval has passed. NVD is also read at once when what it covers changes (`NvdScope` or `MaxAgeDays`), so turning on High doesn't wait up to `NvdInterval`. A feed error is stored per feed and shown on the dashboard; a success clears it.
2. Match each advisory's description against the highlight keywords (plain text, case-insensitive). The first match is stored.
3. Merge into the table by CVE id. Feeds know different things (NVD has the score, KEV knows it's exploited), so a merge keeps the best of each and reports which rows are new and which just became exploited.
4. **First read of a feed is a baseline**: everything is recorded and marked as already digested, nothing alerts. Turning the feature on never sends a week of CVEs at once. For NVD the baseline key includes what the read covers (`AdvisoryRules.NvdScope`: `VendorScores`, `IncludeHigh`, and the keywords in Keywords mode), so changing one of those makes the next read a new baseline and a backlog that newly qualifies is recorded quietly.
5. After that, raise `AdvisoryAlert` for a new advisory that is actively exploited or is Critical and matches a keyword, and for any known advisory that just became exploited. Alerted ones are marked digested so the digest doesn't repeat them.
6. Once a day after `DigestHourUtc`, send one `AdvisoryDigest` listing up to 30 waiting advisories (CVE id, score, first 140 characters), then mark them digested.
7. Remove advisories older than `MaxAgeDays` (default 7, at most 120 for NVD).

**What is shown (`AdvisoryRules.IsShown`)**: Critical, plus everything actively exploited, plus High only when `IncludeHigh` is on. Keyword matches are pinned to the top of the dashboard list. For NVD, `AdvisoryRules.TrustsScore` also decides whether a score from the reporting vendor counts (`VendorScores`: All, Keywords for keyword matches only, or Off).

**Top three (`AdvisoryRules.Top`)**: of what is shown, those published or added to CISA's list in the last two days (`TopWindow`), ordered by newly added to CISA's list, then Critical with a keyword match, then score, then newest. There is no news signal to rank by, so CISA confirming attacks stands in for it. Each advisory carries a `Product`: from the reporting vendor's `affected` list in NVD, else NVD's first CPE name, or from CISA's `vendorProject` and `product`; `ProductName` adds the vendor only when the product doesn't already name it.

Advisory events use the source id `security-advisories`. Channels only get them by ticking "Security alerts" or "Daily security digest" (event kinds `AdvisoryAlert`, `AdvisoryDigest`); a channel's provider list doesn't filter them.

**Settings** (`StatusRelay:Advisories`, or the settings screen, which then replaces the file's section): `Enabled`, `Keywords`, `IncludeHigh`, `IncludeMicrosoft`, `MaxAgeDays`, `VendorScores`, `DigestHourUtc`, `NvdApiKey` (encrypted when saved on the screen), `NvdInterval`, `KevInterval`.

## Web API, dashboard and admin screen

The browser talks to a JSON API under `/api`; the page is static files with no build step. Every `/api` route requires the View policy, and anything that changes state adds the Admin policy.

**Endpoints**

| Route | Policy | Returns or does |
| --- | --- | --- |
| `GET /api/dashboard` | View | Everything the page needs in one call: sources sorted worst first, open incidents, upcoming maintenance, recent events. The answer is the same for every viewer, so `DashboardCache` keeps it until this copy writes to the store, the settings change, or 5 s pass (which covers writes by another copy) |
| `GET /api/sources`, `/api/sources/{id}` | View | Source views (health, incidents, components, last error) |
| `GET /api/events` | View | History; filters `source`, `from`, `to`, `impact`, `limit` |
| `GET /api/advisories` | View | Advisories; filters `severity`, `keyword`, `from`, `to`, `exploited`; plus feed problems and whether the feature is on |
| `GET /api/advisories/top` | View | Up to three advisories from the last two days, ranked by `AdvisoryRules.Top`, for the strip under the provider list |
| `GET /api/setup` | View | Read-only copies with `ReadOnlyDownload` only: sources and advisory settings as `statusrelay.json`; 404 otherwise |
| `GET /api/channels` | View | Channels with delivery summary (pending, failed, last sent, last error) and any settings problem |
| `GET /api/me` | anonymous | Who you are, sign-in mode, `canView`, `canAdmin`, whether the admin key is accepted, and `readOnly` with its link |
| `POST /api/refresh` | Admin | Poll one or all sources now |
| `POST /api/detect` | Admin | Auto-detect a status page; returns a config snippet |
| `POST /api/channels/{id}/test` | Admin | Send a test message (once per 30 s) |
| `GET /api/config/export` | Admin | Current setup as YAML, secrets left out unless they are `env:`/`file:` references |
| `GET /api/admin/config` | Admin | All sources, channels, connections and advisory settings, each flagged managed or from file, secrets masked |
| `POST`/`PUT`/`DELETE /api/admin/{sources,channels,connections}[/{id}]` | Admin | Add, change, remove managed entries |
| `PUT`/`DELETE /api/admin/advisories` | Admin | Save advisory settings, or go back to the file's |
| `POST /hooks/{id}/{token}` | token | Inbound webhook from a provider |
| `GET /health` | anonymous | Health checks, including whether the poller and database are working |
| `GET /metrics` | optional bearer token | Prometheus metrics, when turned on |

Responses are shaped by view records in `Views.cs` (`SourceView`, `IncidentView`, `ChannelView`), not the stored model, so internal fields never leak. Enums are sent as strings.

**Admin API rules (`AdminApi.cs`)**

- Only managed entries can be changed; a config-file entry returns 404 with "edit it in the file".
- Ids are slugs of the name and must be unique across file and managed entries.
- Secrets come back as `********`. Sending the mask back keeps the saved value, but only if nothing about where it connects changed. Change a URL or host and the secrets must be typed again, so a saved secret can't be redirected to someone else's server.
- Every save is validated with the same code the app uses at runtime (`ChannelRegistry.FindProblem`, adapter type checks, connection kinds), so the screen can't save something that won't work.
- A connection still used by a source or channel can't be removed.

**The page (`wwwroot`)**

| File | Lines | Role |
| --- | --- | --- |
| `index.html` | 175 | Sections: headline, read-only note, providers, add a provider, open incidents, upcoming maintenance, security advisories, notifications, settings, history |
| `app.js` | 599 | Dashboard: `load()` fetches `/api/dashboard`, renders everything; refreshes every 30 s while the tab is visible and on return to it |
| `settings.js` | 533 | Admin screen: one generic form per kind driven by `SOURCE_FORMS`, `CHANNEL_FORMS`, `CONNECTION_FORMS` and the `FIELDS` label/help table |
| `help.js` | 57 | The "?" buttons and their texts (`SECTION_HELP`) |
| `app.css` | 391 | Light and dark themes through CSS variables |

All provider text is set with `textContent` through a small `el()` helper, never `innerHTML`, and links are only made from http/https URLs. The page has no inline scripts or styles (`el()` sets attributes, never a `style`), which the Content-Security-Policy requires. Static files are served with `Cache-Control: no-cache`, so an upgrade is picked up on the next load. Live updates (SignalR) were left out on purpose; the design allows auto-refresh instead.

## Security

Security rests on four rules: bad sign-in settings stop the app rather than leave it open; secrets are never written in plain text by the app or returned by the API; provider text is treated as hostile everywhere it is shown or sent; and outbound requests the app makes on a user's behalf can't reach the server's own network.

**Sign-in modes (`Auth.cs`, `StatusRelay:Auth`, read once at startup)**

| Mode | How people sign in | Roles |
| --- | --- | --- |
| `None` | No sign-in. Everyone can view; admin needs `X-Admin-Key` if one is set, otherwise everything is open (trusted network only, and the settings screen says so) | — |
| `Local` | Accounts in config with ASP.NET Core `PasswordHasher` hashes (`hash-password` reads the password from stdin). Cookie session | Per account: Viewer or Admin |
| `Oidc` | Any OpenID Connect provider (Entra ID, Okta, Keycloak…) | From a roles/groups claim, or listed admin users |
| `ProxyHeader` | A trusted reverse proxy passes the user in a header. Only `TrustedProxies` can set it | From a header |
| `Windows` | Negotiate (Kerberos/NTLM), for IIS or intranets | `WindowsRoleClaims` makes `AdminUsers` / `AdminGroups` Admin, everyone else Viewer |

Two policies, `View` and `Admin`, guard every endpoint. `AnonymousViewer` lets anyone view while admin still needs sign-in. `X-Admin-Key` works in any mode and is compared in constant time. In Windows mode `/api/me` needs sign-in (unless `AnonymousViewer` is on), which is what makes the browser offer Windows sign-in.

Validation at startup refuses an unknown mode, Local without users, OIDC without an authority or client id, and ProxyHeader without trusted proxies. A cookie is re-checked on every request, so a session from another mode, or a local account that was removed or changed role, ends at once. Login has its own rate limit and runs the full password check even for unknown names, so response time doesn't reveal which names exist. Inbound webhooks are rate limited too and need the source's token in the path.

**Secrets**

| Where | Protection |
| --- | --- |
| Config files | `env:NAME` / `file:PATH` references, resolved at the moment of use |
| Settings screen saves | Encrypted with Data Protection (`enc:…`), keys in `data/keys` |
| The keys in `data/keys` | Plain files by default. `StatusRelay:KeyProtection:Mode` (`KeyProtection.cs`) encrypts them with Windows DPAPI (`Dpapi` for the app's account, `DpapiMachine` for the machine) or a certificate (`Certificate`, a .pfx with its password as an `env:`/`file:` reference). Bad settings stop startup; keys written before protection was on are named in a startup warning |
| API responses | Masked as `********`; export leaves secrets out |
| Errors and logs | Never quote webhook addresses, tokens or passwords (`SafeError`, status codes only) |
| Saving a masked value | The saved secret is kept only if the host or URL it goes to didn't change |

**Untrusted provider text**

- Browser: only `textContent`, links only from http/https.
- Channels: each escapes for its own format (Slack `<!channel>`, Google Chat `<users/all>`, Discord and Matrix mentions off, Teams Markdown links neutralised, Telegram plain text, JSON-escaped custom bodies).
- Templates: placeholders are expanded in one pass, so text that contains `{title}` can't inject other values.
- Email subjects: line breaks removed, so text can't add mail headers.

**Outbound requests**

The "Add a provider" helper (`/api/detect`, admin only) refuses non-http(s) URLs and any typed address on a loopback, private or link-local range, with a clear message. The real guard sits on its own HTTP client: `PublicAddresses.ConnectAsync` checks the address every connection actually goes to, so redirects, feed links found on the page and DNS answers that change later can't reach the server's own network either. That client uses no proxy, because the check must see the real destination. An `auto` source in the config isn't limited this way, since an admin may point it at an internal page. Plugins run with full app rights, so only trusted DLLs should go in `plugins/`.

**Browser protections**

A small middleware in `Program.cs` (constants in `SecurityHeaders`) adds these to every response, API and static files alike:

| Header | Value | Stops |
| --- | --- | --- |
| `Content-Security-Policy` | `default-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'` | Scripts, styles or forms from anywhere but the app; being shown inside another site's frame |
| `X-Frame-Options` | `DENY` | Framing, for older browsers |
| `X-Content-Type-Options` | `nosniff` | Browsers guessing a file is a script |
| `Referrer-Policy` | `no-referrer` | The dashboard address leaking to provider sites through links |

The sign-in cookie is `HttpOnly` and `SameSite=Lax`. It is always `Secure` when `StatusRelay:PublicUrl` starts with https (`StatusRelayAuth.CookiePolicy`), so it stays Secure behind a proxy that ends TLS even if `TrustedProxies` isn't set; otherwise it follows the request.

**Public read-only copy**

`StatusRelay:Auth:ReadOnly` is for a copy anyone on the internet can look at. It is enforced in two places, so neither the page nor a stray setting can undo it:

1. `CanAdmin` returns false before anything else. Every admin route and admin control goes through it, so changes are refused even with the admin key or an admin sign-in. `/api/me` reports `readOnly`, and the page hides Check now, Add a provider, the settings screen and the sign-in buttons, and shows a panel (`#readonly-note`) explaining what a full install does, with an optional `ReadOnlyLink`. With `ReadOnlyDownload` also on, `GET /api/setup` returns `YamlConfig.ExportShared` as `statusrelay.json` (sources and advisory settings only; no references, secret-looking settings or user info in addresses) and the panel links to it; otherwise it is 404, and it always is on a full install.
2. A `PostConfigure` registered in `AddStatusRelayAuth`, which runs after `ManagedConfig`, removes channels, connections, sources that use a connection, and `inbound` and `email` sources, every time the options are built. So a copy sends nothing, holds no credentials and takes nothing in, whatever the config file or a settings entry saved earlier says.

Anything added later that sends, stores a credential or accepts input from outside must be dropped there too.

## Operations

**Running it**

| Way | Notes |
| --- | --- |
| `dotnet run --project src/StatusRelay.Web` | Development, on http://localhost:5080 |
| Docker | `Dockerfile` builds a small runtime image; CI publishes it to `ghcr.io/jkullappagari/statusrelay` on every push to `main` and on `v*` tags |
| docker-compose | App plus an optional PostgreSQL; `config/` and `data/` are mounted volumes |
| IIS | `docs/iis.md`: publish, app pool with no managed code, Windows sign-in if wanted |

What must persist between restarts: `config/` (the config file) and `data/` (the SQLite database, `managed-config.json` with the settings saved on the screen, and the Data Protection keys that decrypt `enc:` secrets). Losing `data/keys` means re-entering secrets saved from the settings screen.

**Watching it**

- `/health` runs `PollerHealthCheck`, which reads the stored source states: it reports degraded when every source is failing. Its data shows how many sources were checked and are failing, and whether this copy is the active one; a standby copy is healthy.
- `/metrics` (off unless `Metrics:Enabled`) gives Prometheus gauges: per source its health (0–5), whether it is failing, when it was last read and its open incidents; per channel its pending and given-up messages. `Metrics:Token` makes it need a bearer token.
- Logs go through the normal ASP.NET Core logging, never with secrets. Plugin loading and config problems are logged at startup in plain words.

**Testing**

One xUnit project, `tests/StatusRelay.Tests`, nearly 400 tests. They fall into five kinds:

| Kind | What runs for real | Examples |
| --- | --- | --- |
| Unit | One class, with saved data or fakes | Adapters against saved provider responses in `Fixtures/`; `ChangeDetector`; routing rules, quiet hours and templates; each channel's message format and error handling against a fake HTTP handler; poll back-off; conditional requests; regex limits; which addresses count as private or local |
| In-process integration | The real ASP.NET Core host (`WebApplicationFactory`), or several real classes over a real database | Admin API saves and secret masking; the security headers and Secure cookie; read-only mode refusing changes and dropping channels and connections; every sign-in mode, including Windows sign-in over a real Kestrel port; inbound webhooks through to stored incidents and events; YAML import and export; plugin loading; router + dispatcher + delivery log on SQLite (retries, order, restarts); the instance lease with two copies; the provider helper making no connection to a local page |
| Integration against real servers | PostgreSQL 17, SQL Server 2022 and GreenMail | The store contract tests run the same cases on all three databases; mail tests send over SMTP and read over IMAP and IDLE, including attachments and non-ASCII text |
| End-to-end | The whole app with its background services and a SQLite database; only the network is faked | `EndToEndTests`: a Statuspage-style provider's page gains an incident, and a webhook channel receives the alert, through the poller, change detection, the store, routing, the delivery log and the dispatcher. The first check is a quiet baseline, the resolution is sent too, and each alert arrives exactly once |
| Browser | Headless Chromium (Playwright) driving the real app on a Kestrel port; only providers are faked | `BrowserTests`: the dashboard shows a provider; history filters by provider and severity; security advisories show and filter to actively exploited; every source, channel and connection type the server knows has a settings form, and each one draws; a channel added and edited on the settings screen keeps its saved address while it is masked; changing a channel's address while its token is masked shows why the save was refused. `ReadOnlyBrowserTests`: a read-only copy shows its explanation and link, hides every admin control, and downloads its setup. Any script or console error fails the test |

The real-server tests run when `STATUSRELAY_TEST_POSTGRES`, `STATUSRELAY_TEST_SQLSERVER` and `STATUSRELAY_TEST_MAIL` (host,smtpPort,imapPort) are set, and are skipped otherwise.

CI (`.github/workflows/ci.yml`): a `build` job starts PostgreSQL 17, SQL Server 2022 and GreenMail as services, installs Playwright's Chromium, sets all four test variables and runs every test; then a `docker` job builds the image, starts it, checks that `/health`, the page and the Content-Security-Policy header answer, and only then pushes it.

**Not covered by automated tests**

- **Parts of the browser.** The add-a-provider helper (it refuses addresses that aren't public, which is what a faked provider is), the sign-in screens, the "?" help texts and how the pages look are still checked by hand.
- **Live services.** Provider pages were checked by hand against the live sites on 31 Oct 2026. Teams, Slack, Google Chat, Telegram, Gotify, Matrix, PagerDuty and OAuth email have only run against fakes.

## Extending

The two extension points are small interfaces, and everything else (polling, change detection, storage, routing, retries, the dashboard) works with new types without changes.

| To add | Implement | Contract |
| --- | --- | --- |
| A source type | `ISourceAdapter` | `Type` (the config value) and `FetchAsync(source, ct)` returning a `SourceSnapshot`. Throw on failure; the poller handles back-off and "source failing" events |
| A channel | `INotificationChannel` | `Type`, `FindProblem(channel)` (plain-words problem or null, shown on the settings screen and checked before sending) and `SendAsync(channel, message, ct)`. Throw `NotificationException` with `permanent: true` for errors a retry won't fix |

**Two ways to plug one in**

1. Built in: add the class under `Sources/` or `Notifications/` and register it as a singleton in `Program.cs`.
2. Plugin: build a class library against `StatusRelay.Core` and drop the DLL in `plugins/` (or `StatusRelay:PluginsPath`). `PluginLoader` registers every public `ISourceAdapter` and `INotificationChannel` it finds. A plugin that fails to load is logged and skipped, not fatal. Plugins run with full trust.

**Checklist for a built-in type**

- Settings form: add an entry to `SOURCE_FORMS` or `CHANNEL_FORMS` in `settings.js`, with labels and help in `FIELDS`.
- Secret settings: list them so the admin API masks and encrypts them.
- Untrusted text: escape provider text for the target format.
- Tests: saved responses in `Fixtures/` for adapters, a fake handler for channels, and a `FindProblem` case for each required setting.
- Docs: a row in the README's source or channel table.

## Open items and decisions

Open work is tracked in [GitHub Issues](https://github.com/JKullappagari/statusrelay/issues). Points that were looked at and decided against are listed here, with the reason, so they don't come up again.

**Considered and decided against**

- **`MERGE` with `ROWLOCK` on SQL Server.** Writes are already one at a time through the store's write gate, and `HOLDLOCK` covers the rest.
- **A write gate that depends on the database type.** It costs little, and with the instance lease only one copy writes anyway.
- **Keeping a masked secret when the address changes, or leaving secrets out of saves.** That would let an admin session point a channel at its own server and receive the stored secret. The save is refused with a message instead, and `BrowserTests` checks it.
- **Serializable isolation for the lease.** The lease is one `UPDATE … WHERE`, which is safe at the default read committed on all three databases; serializable would add retry errors.
- **Ordering per incident instead of per channel.** Retryable failures (5xx, 429, timeouts) almost always mean the whole service is down, and holding the channel respects `Retry-After`.
- **Streaming HTML into AngleSharp, and a cancellation token for parsing.** Responses are capped by `MaxResponseMegabytes` (32), and the page-change check needs the text anyway. Worth revisiting only if the app runs in under about 512 MB.
- **Live updates (push to the browser).** Auto-refresh does the job, as the design allows.
