# StatusRelay – notes for Claude Code

Self-hosted, open-source (MIT) status page aggregator. Watches third-party provider status pages,
shows them on one dashboard, detects changes, and relays them to channels.
How the code fits together: `docs/architecture.md`.

## Stack and conventions
- .NET 10, ASP.NET Core minimal APIs. NuGet packages in src/ are limited to Microsoft.Data.Sqlite, Npgsql and Microsoft.Data.SqlClient (no EF Core), the OpenIdConnect and Negotiate authentication packages, MailKit, YamlDotNet and AngleSharp, each because the design names the feature and the shared framework can't do it. Add others only for a strong reason.
- The admin screen is `wwwroot/settings.js`, `src/StatusRelay.Web/AdminApi.cs` and `ManagedConfig`, which adds saved entries to the options, so nothing else needs to know about it. API responses must mask secrets.
- Sign-in lives in `src/StatusRelay.Web/Auth.cs`. Bad sign-in settings must stop startup, never fall back to open. New API endpoints go in the `api` group, and admin actions add `RequireAuthorization(AuthPolicies.Admin)`.
- `src/StatusRelay.Core` – model, adapters (`Sources/`), poller and change detection (`Polling/`), notifications (`Notifications/`), storage (`Storage/`).
- Provider text is untrusted: channels escape it for their format (Slack, Teams, Discord) and errors never quote webhook addresses.
- `src/StatusRelay.Web` – host, JSON API (`Program.cs`), plain HTML/CSS/JS dashboard in `wwwroot/` (no build step; provider text only via textContent).
- `tests/StatusRelay.Tests` – xUnit. Adapter tests use saved provider responses in `Fixtures/`.
- Sources are configured in `config/statusrelay.json` (copy from `statusrelay.example.json`); reloads without restart.
- State and history are stored in SQLite (`data/statusrelay.db`), PostgreSQL or SQL Server. `SqlStatusStore` holds the shared logic, so its SQL must run on all three; subclasses only create tables and supply what differs. Old `state.json` and `events.jsonl` files are imported into SQLite on first start.
- To run the store tests against other databases, set `STATUSRELAY_TEST_POSTGRES` and `STATUSRELAY_TEST_SQLSERVER` to connection strings. `STATUSRELAY_TEST_MAIL` (host,smtpPort,imapPort) runs the mail tests against a real server such as GreenMail. `STATUSRELAY_TEST_BROWSER=1` runs the Playwright tests of the dashboard and settings screen (`BrowserTests.cs`), after `pwsh tests/StatusRelay.Tests/bin/Debug/net10.0/playwright.ps1 install chromium`. CI does all four.
- Plain, user-facing wording in UI and docs (sentence case, no jargon).

## Commands
- `dotnet build`
- `dotnet test`
- `dotnet run --project src/StatusRelay.Web` then open http://localhost:5080

## Status (end of phase 1, 30 Oct 2026)
Done: Statuspage, Status.io, incident.io, RSS/Atom and generic JSON adapters; auto-detect; component filters;
change detection (opened/updated/resolved, maintenance lifecycle, component changes, source failing/recovered);
SQLite store; back-off and conditional requests (ETag / Last-Modified); dashboard with row headlines, update
timelines and a filterable history; /api/* endpoints; /health; Dockerfile, docker-compose, IIS guide, CI workflow.

The Docker image was built and run on 4 Nov 2026, with SQLite and with PostgreSQL. CI runs on GitHub with PostgreSQL, SQL Server and GreenMail, and publishes an image to GitHub Container Registry on every push to main.
SendGrid, ABBYY, Discourse and Docebo pass auto-detect but have not been polled. Docebo is on Statuspage, not Status.io as the design says.

Checked against live pages on 31 Oct 2026 (all 10 example sources read; HaloITSM and Let's Encrypt via Status.io work).
Fixed then: maintenance start times (Statuspage `started_at` and Status.io `datetime_open` are when the notice
was posted), component names shared across groups (Twilio), dashboard order and the upcoming maintenance list.
`dotnet test` passes with real xUnit and the current package versions.

Known quirks of live pages:
- Cloudflare marks re-routed data centres as "major outage", so it nearly always shows as having problems
  unless a component filter is set.
- status.atlassian.com has no components (it only links to per-product pages).
- OpenAI is read through the history RSS fallback, so it has no component list unless `widgetUrl` is set.

Phase 2 (notifications) is done: routing rules, quiet hours, templates, a delivery log with retries, and email, Teams, Slack, Discord, ntfy, webhook and Apprise channels. These were tested against local fake receivers, not real Teams or Slack. Google Chat, Telegram, Gotify, Matrix and PagerDuty are in the design but not built; Apprise can reach most of them.

Phase 3 is done: None, Local, Oidc and ProxyHeader sign-in with Viewer and Admin roles; connections; Azure DevOps, Zendesk, Microsoft 365 and Azure Service Health. Connections live in the config file with env:/file: secrets; there is no admin screen, so nothing is encrypted by the app itself. Windows authentication and Entra certificates are not built. Azure DevOps is checked against the live API. Zendesk had no incidents to read when checked, so its incident fields, and Microsoft 365 and Azure Service Health (no credentials available), are written from documentation and tested only against fakes.

Phase 4 is done: HTTP probe, page-change detection, inbound webhooks and IMAP email. Page change uses text markers rather than the CSS selector the design mentions, because that would need an HTML parser package. Email polls rather than using IDLE, and has never run against a real IMAP server; only its parsing is tested.

Phase 5 is done: NVD, CISA KEV and Microsoft feeds, a dashboard section, and alerts and a daily digest through the normal delivery log. NVD is read without its `cvssV3Severity` filter, which only matches NVD's own score and so missed CVEs still being analysed; severity is judged in `ReadNvdAsync` from NVD's score, else the reporting vendor's, as `VendorScores` (All, Keywords, Off) allows. `MaxAgeDays` defaults to 7. NVD's baseline key includes `AdvisoryRules.NvdScope`, so changing what NVD covers records the newly included backlog without alerting, and the next NVD read happens at once. The dashboard shows the top three advisories of the last two days under the provider lamps (`/api/advisories/top`, `AdvisoryRules.Top`), with each advisory's `Product`.

After phase 6: admin screen with encrypted secrets; Google Chat, Telegram, Gotify, Matrix and PagerDuty channels; email through MailKit with OAuth and port 465; Entra certificates; Prometheus metrics. These channels and OAuth email have only run against stubs and fakes. Also added: SQL Server storage, Windows sign-in, IMAP IDLE and the page-change CSS selector. Security advisory settings can be saved on the settings screen (they replace the file's Advisories section), channel events are checkboxes, and a channel's provider list no longer filters advisory events. Email channels can send through a shared `smtp` connection (`mailServer` setting), so they only need recipients. The page has "?" help buttons (`wwwroot/help.js`) and friendly setting labels (`FIELDS` in `settings.js`). Real SMTP and IMAP are tested against GreenMail in CI. Several copies can share a database: `InstanceLease` (a settings row) lets only the active one poll, check advisories and send; the others stay on standby. Lease expiry is judged by the database's clock (`ClockSql` per store), so copies with different clocks agree; tests pass a fixed time instead. Provider responses are capped (`MaxResponseMegabytes`, 32). IMAP reads only headers and the text part. A message that has failed 3 times waits on its own so newer ones can pass. AdminLabs pages (Document360) use the `adminlabs` type (`/status/api/id/{pageId}`); only all-clear replies have been seen, so its open-incident and maintenance fields are a best guess. The "Add a provider" helper (`/api/detect`) uses its own HTTP client whose `PublicAddresses.ConnectAsync` refuses private and local addresses on every connection, redirects and linked feeds included; `auto` sources from the config use the normal client. The helper adds `https://` to an address typed without one (`NormaliseUrl`), and `KnownPages` in `SourceTypeDetector` maps pages built in the browser (Microsoft, Azure, Zendesk) to their feeds, matched by host before and after redirects. A page with several feeds returns them as `Choices`, shown as a list on the page. RSS items with a `<status>` element follow it (`Available` closes them), and `json` sources can name `closedStatuses`. Every response gets a strict Content-Security-Policy (`SecurityHeaders` in `Program.cs`): the page must keep using only its own files, with no inline scripts or styles. The sign-in cookie is always Secure when `PublicUrl` is https. CI starts the Docker image and checks `/health` and the headers before pushing it. `Auth:ReadOnly` makes a public look-only copy: `CanAdmin` is always false (so every admin route and control is off, admin key and admin sign-in included), a `PostConfigure` in `Auth.cs` drops channels, connections, sources with a connection, and inbound and email sources, and the page shows `#readonly-note` with an optional `ReadOnlyLink`. `ReadOnlyDownload` adds "Download this setup" (`/api/setup`, `YamlConfig.ExportShared`): sources and advisory settings only, nothing secret; visitors change their own copy, never the shared one. Setting names with a colon (`header:NAME`) are split into levels by the configuration system; `SettingKeys.Restore` puts the full name back after binding, for files and environment variables alike. New admin features must go through `CanAdmin`, and anything new that sends, stores credentials or accepts input must be dropped there too. Pushes for a source go through `IStatusStore.UpdateSourceAsync`, which holds a per-source database lock (`SourceLockSql`), so copies sharing a database apply them one at a time. `DashboardCache` keeps `/api/dashboard` until the store's `WriteCount` or the options change, or 5 s pass. A retryable error reply makes the dispatcher try the next message once; only if that fails too does the channel wait. `webhook` channels sign with `signingSecret` (`X-StatusRelay-Signature`). `StatusRelay:KeyProtection` (`KeyProtection.cs`) can encrypt `data/keys` with DPAPI or a certificate. Open work is in GitHub Issues; points decided against are listed at the end of `docs/architecture.md`, the technical architecture; keep it up to date when the design changes. Not built, by choice: live updates, because the design offers auto-refresh as the alternative and that exists.

## Roadmap
6. Still to do: version 1.0 (tag `v1.0.0`; CI already tags images from `v*` tags). Plugins, YAML import/export, the PostgreSQL store and published images are done.
