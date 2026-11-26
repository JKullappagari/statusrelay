// StatusRelay dashboard. Plain JavaScript, no build step.
// All provider text comes from third parties, so it is only ever inserted with textContent.
"use strict";

const REFRESH_MS = 30_000;

const HEALTH_LABEL = {
  Operational: "Operational",
  Maintenance: "Maintenance",
  Degraded: "Degraded performance",
  PartialOutage: "Partial outage",
  MajorOutage: "Major outage",
  Unknown: "No data",
};

const STATE_LABEL = {
  Investigating: "Investigating",
  Identified: "Identified",
  Monitoring: "Monitoring",
  Resolved: "Resolved",
  MaintenanceScheduled: "Scheduled",
  MaintenanceInProgress: "In progress",
  MaintenanceCompleted: "Completed",
  Unknown: "Open",
};

const EVENT_LABEL = {
  IncidentOpened: "New incident",
  IncidentUpdated: "Update",
  IncidentResolved: "Resolved",
  MaintenanceScheduled: "Maintenance scheduled",
  MaintenanceStarted: "Maintenance started",
  MaintenanceCompleted: "Maintenance completed",
  ComponentChanged: "Component changed",
  SourceFailing: "Cannot read source",
  SourceRecovered: "Source readable again",
  PageChanged: "Page changed",
  AdvisoryAlert: "Security advisory",
  AdvisoryDigest: "Security digest",
};

const PROBLEM = new Set(["Degraded", "PartialOutage", "MajorOutage"]);

// Worst last, matching the server's order, so the most serious incident can be picked for a provider's row.
const SEVERITY = ["Unknown", "Operational", "Maintenance", "Degraded", "PartialOutage", "MajorOutage"];

// ---- talking to the server --------------------------------------------------

function adminKey() {
  try { return sessionStorage.getItem("adminKey"); } catch { return null; }
}

/** fetch, plus the admin key when this tab has one. */
function api(path, options = {}) {
  const key = adminKey();
  return fetch(path, key ? { ...options, headers: { ...options.headers, "X-Admin-Key": key } } : options);
}

let me = { canView: false, canAdmin: false };

// ---- small DOM helpers ----------------------------------------------------

function el(tag, attrs = {}, ...children) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(attrs)) {
    if (value === null || value === undefined || value === false) continue;
    if (key === "class") node.className = value;
    else if (key === "dataset") Object.assign(node.dataset, value);
    else node.setAttribute(key, value === true ? "" : String(value));
  }
  for (const child of children.flat()) {
    if (child === null || child === undefined || child === false) continue;
    node.append(child instanceof Node ? child : document.createTextNode(String(child)));
  }
  return node;
}

/** Only http(s) links from providers are made clickable. */
function safeUrl(url) {
  if (!url) return null;
  try {
    const parsed = new URL(url, location.href);
    return parsed.protocol === "http:" || parsed.protocol === "https:" ? parsed.href : null;
  } catch {
    return null;
  }
}

function link(url, text) {
  const href = safeUrl(url);
  return href ? el("a", { href, target: "_blank", rel: "noopener noreferrer" }, text) : text;
}

const relative = new Intl.RelativeTimeFormat(undefined, { numeric: "auto" });

function ago(iso) {
  if (!iso) return "";
  const seconds = (new Date(iso).getTime() - Date.now()) / 1000;
  const abs = Math.abs(seconds);
  if (abs < 60) return relative.format(Math.round(seconds), "second");
  if (abs < 3600) return relative.format(Math.round(seconds / 60), "minute");
  if (abs < 86400) return relative.format(Math.round(seconds / 3600), "hour");
  return relative.format(Math.round(seconds / 86400), "day");
}

const dateTime = new Intl.DateTimeFormat(undefined, { dateStyle: "medium", timeStyle: "short" });
const shortTime = new Intl.DateTimeFormat(undefined, { month: "short", day: "numeric", hour: "2-digit", minute: "2-digit" });

function timeEl(iso, formatter = dateTime, text) {
  if (!iso) return "";
  return el("time", { datetime: iso, title: dateTime.format(new Date(iso)) }, text ?? formatter.format(new Date(iso)));
}

function joinNames(names) {
  if (names.length <= 1) return names.join("");
  if (names.length === 2) return `${names[0]} and ${names[1]}`;
  return `${names.slice(0, -1).join(", ")} and ${names[names.length - 1]}`;
}

// ---- rendering ---------------------------------------------------------------

function renderAnswer(data) {
  const headline = document.getElementById("headline");
  const subline = document.getElementById("subline");
  const { sources, counts } = data;

  if (sources.length === 0) {
    headline.textContent = "No providers are being watched yet.";
    subline.textContent = me.canAdmin ? "Add your first status page below to start." : "Providers are added by whoever runs this copy.";
  } else {
    const problems = sources.filter(s => PROBLEM.has(s.health));
    const maintenance = sources.filter(s => s.health === "Maintenance");
    const pending = sources.filter(s => s.pending);

    if (problems.length > 0) {
      const names = problems.slice(0, 3).map(s => s.name);
      const more = problems.length > 3 ? ` and ${problems.length - 3} more` : "";
      headline.textContent = problems.length === 1
        ? `${names[0]} is having problems.`
        : `${joinNames(names)}${more} are having problems.`;
    } else if (pending.length === sources.length) {
      headline.textContent = `Checking ${sources.length} providers for the first time…`;
    } else {
      // A watched page says nothing about health, so it isn't counted as working.
      const working = sources.filter(s => s.health === "Operational" || s.health === "Maintenance").length;
      headline.textContent = working === 1 ? "1 provider is working normally." : `All ${working} providers are working normally.`;
    }

    const notes = [];
    const watched = sources.filter(s => s.type === "pagechange" && !s.pending && !s.isFailing);
    if (watched.length) notes.push(`${watched.length} ${watched.length === 1 ? "page is" : "pages are"} only watched for changes, so ${watched.length === 1 ? "its" : "their"} health isn't known.`);
    if (pending.length && pending.length < sources.length) notes.push(`${pending.length} ${pending.length === 1 ? "provider hasn't" : "providers haven't"} been checked yet.`);
    if (maintenance.length) notes.push(`${joinNames(maintenance.map(s => s.name))} ${maintenance.length === 1 ? "is" : "are"} in maintenance.`);
    if (counts.failing) notes.push(`${counts.failing} ${counts.failing === 1 ? "source can't" : "sources can't"} be read right now, so ${counts.failing === 1 ? "its" : "their"} status is unknown.`);
    subline.textContent = notes.join(" ");
  }

  const lamps = document.getElementById("lamps");
  lamps.replaceChildren(...sources.map(s =>
    el("a", {
      class: `lamp${PROBLEM.has(s.health) ? " is-problem" : ""}`,
      href: `#src-${s.id}`,
      role: "listitem",
      dataset: { health: s.health },
      title: `${s.name}: ${HEALTH_LABEL[s.health] ?? s.health}`,
    }, s.name)));
  lamps.hidden = sources.length === 0;
}

const UPCOMING_SHOWN = 5;

function renderIncidents(incidents) {
  // The API lists upcoming maintenance last, soonest first.
  const current = incidents.filter(x => x.incident.state !== "MaintenanceScheduled");
  const upcoming = incidents.filter(x => x.incident.state === "MaintenanceScheduled");

  document.getElementById("incidents-section").hidden = current.length === 0;
  document.getElementById("incidents").replaceChildren(...current.map(incidentItem));
  document.getElementById("incidents-count").textContent = `(${current.length})`;

  document.getElementById("upcoming-section").hidden = upcoming.length === 0;
  document.getElementById("upcoming").replaceChildren(...upcoming.slice(0, UPCOMING_SHOWN).map(incidentItem));
  document.getElementById("upcoming-count").textContent = `(${upcoming.length})`;
  const more = document.getElementById("upcoming-more");
  const rest = upcoming.slice(UPCOMING_SHOWN);
  more.hidden = rest.length === 0;
  more.querySelector("summary").textContent = `Show ${rest.length} more`;
  more.querySelector("ol").replaceChildren(...rest.map(incidentItem));
}

const openTimelines = new Set();

/** Earlier updates, folded away. The newest is already shown above it as the incident's message. */
function timelineEl(key, updates) {
  const earlier = (updates ?? []).slice(1);
  if (earlier.length === 0) return null;
  const details = el("details", { class: "timeline", open: openTimelines.has(key) },
    el("summary", {}, earlier.length === 1 ? "Show 1 earlier update" : `Show ${earlier.length} earlier updates`),
    el("ol", {}, earlier.map(u =>
      el("li", {},
        u.at ? timeEl(u.at) : null,
        u.state !== "Unknown" ? [u.at ? " · " : "", el("strong", {}, STATE_LABEL[u.state] ?? u.state)] : null,
        u.message ? el("div", {}, u.message) : null))));
  details.addEventListener("toggle", () => details.open ? openTimelines.add(key) : openTimelines.delete(key));
  return details;
}

function incidentItem({ sourceId, sourceName, incident: i }) {
  const upcoming = i.state === "MaintenanceScheduled";
  const health = i.impact === "Unknown" ? (i.isMaintenance ? "Maintenance" : "Degraded") : i.impact;
  let when;
  if (upcoming && i.scheduledFor) when = el("span", {}, "Starts ", timeEl(i.scheduledFor));
  else if (i.updatedAt || i.startedAt) when = el("span", {}, "Updated ", timeEl(i.updatedAt ?? i.startedAt, null, ago(i.updatedAt ?? i.startedAt)));

  return el("li", { class: `incident${upcoming ? " is-upcoming" : ""}`, dataset: { health } },
    el("div", {},
      el("div", { class: "provider" }, sourceName),
      el("div", { class: "state" }, STATE_LABEL[i.state] ?? i.state)),
    el("div", { class: "title" }, link(i.url, i.title)),
    el("div", { class: "when" }, when),
    i.latestMessage ? el("p", { class: "msg" }, i.latestMessage) : null,
    i.affectedComponents?.length
      // Semicolons, because component names often contain commas ("SMS, APAC").
      ? el("p", { class: "msg" }, `Affects: ${i.affectedComponents.slice(0, 6).join("; ")}${i.affectedComponents.length > 6 ? "…" : ""}`)
      : null,
    timelineEl(`${sourceId}:${i.externalId}`, i.updates));
}

const openRows = new Set();

/** One line under a provider's name: its most serious active incident, or when it was last checked. */
function rowNote(s) {
  const active = s.incidents.filter(i => i.state !== "MaintenanceScheduled");
  let note = s.lastCheckedAt ? `Checked ${ago(s.lastCheckedAt)}` : null;
  if (active.length) {
    const worst = active.reduce((a, b) => SEVERITY.indexOf(b.impact) > SEVERITY.indexOf(a.impact) ? b : a);
    note = active.length === 1 ? worst.title : `${worst.title} and ${active.length - 1} more`;
  }
  return note ? el("span", { class: "note", title: note }, note) : null;
}

function renderProviders(sources) {
  const list = document.getElementById("providers");
  document.getElementById("no-sources").hidden = sources.length > 0;

  list.replaceChildren(...sources.map(s => {
    const label = s.pending ? (s.type === "inbound" ? "Waiting for first message" : "Waiting for first check")
      : s.isFailing ? "Can't read"
      : s.type === "pagechange" ? "Watching for changes"
      : HEALTH_LABEL[s.health] ?? s.health;
    const details = el("details", { class: "provider-row", id: `src-${s.id}`, dataset: { health: s.health }, open: openRows.has(s.id) },
      el("summary", {},
        el("span", { class: "dot", "aria-hidden": "true" }),
        el("span", { class: "name" }, s.name),
        el("span", { class: "health" }, label),
        rowNote(s)),
      el("div", { class: "provider-detail" },
        s.description ? el("p", {}, s.description) : null,
        s.lastError ? el("p", { class: "error" }, `Last check failed: ${s.lastError}`) : null,
        s.affectedComponents.length
          ? el("ul", {}, s.affectedComponents.map(c => el("li", {}, `${c.group ? c.group + " / " : ""}${c.name}: ${HEALTH_LABEL[c.health] ?? c.health}`)))
          : s.componentCount ? el("p", {}, `All ${s.componentCount} components operational.`) : null,
        el("p", {},
          s.lastCheckedAt ? el("span", {}, "Checked ", timeEl(s.lastCheckedAt, null, ago(s.lastCheckedAt)), ". ") : null,
          s.isFailing && s.lastSuccessAt ? el("span", {}, "Last read ", timeEl(s.lastSuccessAt, null, ago(s.lastSuccessAt)), ". ") : null,
          `Read as ${s.type}. `,
          link(s.url, "Open status page"))));
    details.addEventListener("toggle", () => details.open ? openRows.add(s.id) : openRows.delete(s.id));
    return el("li", {}, details);
  }));
}

const HISTORY_LIMIT = 100;

function renderHistorySources(sources) {
  const select = document.getElementById("history-source");
  const wanted = sources.map(s => s.id).sort().join();
  if (select.dataset.ids === wanted) return;
  select.dataset.ids = wanted;
  const chosen = select.value;
  select.replaceChildren(
    el("option", { value: "" }, "All providers"),
    ...[...sources].sort((a, b) => a.name.localeCompare(b.name)).map(s => el("option", { value: s.id }, s.name)));
  select.value = sources.some(s => s.id === chosen) ? chosen : "";
}

function historyQuery() {
  const value = id => document.getElementById(id).value;
  const query = new URLSearchParams({ limit: HISTORY_LIMIT });
  if (value("history-source")) query.set("source", value("history-source"));
  if (value("history-impact")) query.set("impact", value("history-impact"));
  // Whole days in the viewer's own time zone.
  if (value("history-from")) query.set("from", new Date(`${value("history-from")}T00:00:00`).toISOString());
  if (value("history-to")) query.set("to", new Date(`${value("history-to")}T23:59:59.999`).toISOString());
  return query;
}

let historyRequest = 0;

async function loadHistory() {
  const request = ++historyRequest;
  const query = historyQuery();
  const response = await api(`api/events?${query}`, { headers: { Accept: "application/json" } });
  if (!response.ok) throw new Error(`The server returned ${response.status}.`);
  const events = await response.json();
  // A slower, older request must not overwrite the result of a newer filter.
  if (request === historyRequest) renderEvents(events, query.size > 1);
}

function advisoryQuery() {
  const value = id => document.getElementById(id).value;
  const query = new URLSearchParams({ limit: 100 });
  if (value("advisory-severity")) query.set("severity", value("advisory-severity"));
  if (value("advisory-keyword").trim()) query.set("keyword", value("advisory-keyword").trim());
  if (value("advisory-from")) query.set("from", new Date(`${value("advisory-from")}T00:00:00`).toISOString());
  if (value("advisory-to")) query.set("to", new Date(`${value("advisory-to")}T23:59:59.999`).toISOString());
  if (document.getElementById("advisory-exploited").checked) query.set("exploited", "true");
  return query;
}

let advisoryRequest = 0;

async function loadAdvisories() {
  const request = ++advisoryRequest;
  const query = advisoryQuery();
  const response = await api(`api/advisories?${query}`, { headers: { Accept: "application/json" } });
  if (!response.ok) return;
  const data = await response.json();
  if (request === advisoryRequest) renderAdvisories(data, query.size > 1);
}

function renderAdvisories(data, filtered) {
  document.getElementById("advisories-section").hidden = !data.enabled;
  if (!data.enabled) return;

  document.getElementById("advisories-count").textContent = `(${data.items.length}${data.items.length >= 100 ? "+" : ""})`;
  const problems = Object.entries(data.problems);
  const problem = document.getElementById("advisory-problem");
  problem.hidden = problems.length === 0;
  problem.textContent = problems.map(([feed, message]) => `Couldn't read ${feed}: ${message}`).join(" ");

  const none = document.getElementById("no-advisories");
  none.hidden = data.items.length > 0;
  none.textContent = filtered ? "Nothing matches these filters." : "Nothing to show yet.";

  document.getElementById("advisories").replaceChildren(...data.items.map(a =>
    el("li", { class: "advisory" },
      el("div", { class: "head" },
        el("span", { class: "cve" }, link(`https://nvd.nist.gov/vuln/detail/${encodeURIComponent(a.cveId)}`, a.cveId)),
        a.isExploited ? el("span", { class: "badge exploited" }, "Actively exploited") : null,
        a.keyword ? el("span", { class: "badge pinned" }, a.keyword) : null,
        el("span", { class: "meta" },
          [a.severity, a.score != null ? a.score.toFixed(1) : null].filter(Boolean).join(" "),
          a.publishedAt ? [a.severity || a.score != null ? " · " : "", timeEl(a.publishedAt)] : null)),
      a.description ? el("p", { class: "desc" }, a.description) : null)));
}

/** The strip under the provider list: up to three advisories from the last two days. */
async function loadTopAdvisories() {
  const response = await api("api/advisories/top", { headers: { Accept: "application/json" } });
  if (!response.ok) return;
  const data = await response.json();
  const strip = document.getElementById("top-advisories");
  strip.hidden = !data.enabled || data.items.length === 0;
  document.getElementById("top-advisory-list").replaceChildren(...data.items.map(a => {
    const severity = (a.severity ?? "").toLowerCase();
    return el("li", { class: `top-advisory ${a.isExploited ? "exploited" : severity}` },
      el("span", { class: "dot", "aria-hidden": "true" }),
      el("span", { class: "cve" }, link(`https://nvd.nist.gov/vuln/detail/${encodeURIComponent(a.cveId)}`, a.cveId)),
      a.product ? el("span", { class: "product" }, a.product) : null,
      a.severity || a.score != null
        ? el("span", { class: "meta" }, [a.severity, a.score != null ? a.score.toFixed(1) : null].filter(Boolean).join(" "))
        : null,
      a.isExploited ? el("span", { class: "badge exploited" }, "Actively exploited") : null,
      a.description ? el("span", { class: "desc", title: a.description }, a.description) : null);
  }));
}

document.getElementById("all-advisories").addEventListener("click", () => {
  document.querySelector("#advisories-section details").open = true;
});

const CHANNEL_TYPE = {
  email: "Email",
  teams: "Microsoft Teams",
  slack: "Slack",
  discord: "Discord",
  ntfy: "ntfy",
  webhook: "Webhook",
  apprise: "Apprise",
  googlechat: "Google Chat",
  telegram: "Telegram",
  gotify: "Gotify",
  matrix: "Matrix",
  pagerduty: "PagerDuty",
};

// The outcome of the last test per channel, so a refresh doesn't wipe it while someone is reading it.
const testResults = new Map();

function channelStatus(c) {
  if (!c.enabled) return ["Turned off.", false];
  if (c.problem) return [c.problem, true];
  // A failure older than the last delivery has already fixed itself.
  const failing = c.lastError && (!c.lastSentAt || new Date(c.lastErrorAt) > new Date(c.lastSentAt));
  if (failing) {
    const waiting = c.pending ? ` ${c.pending} waiting to be sent.` : "";
    return [`Last attempt failed ${ago(c.lastErrorAt)}: ${c.lastError}${waiting}`, true];
  }
  const sent = c.lastSentAt ? `Last sent ${ago(c.lastSentAt)}.` : "Nothing sent yet.";
  return [c.pending ? `${sent} ${c.pending} waiting to be sent.` : sent, false];
}

function renderChannels(channels) {
  document.getElementById("channels-section").hidden = channels.length === 0;
  document.getElementById("channels").replaceChildren(...channels.map(c => {
    const [status, isError] = channelStatus(c);
    const result = testResults.get(c.id);
    const button = el("button", { type: "button", class: "test", disabled: !c.enabled || c.problem ? true : null }, "Send test");
    button.addEventListener("click", async () => {
      button.disabled = true;
      button.textContent = "Sending…";
      try {
        const response = await api(`api/channels/${encodeURIComponent(c.id)}/test`, { method: "POST" });
        const data = await response.json().catch(() => ({}));
        testResults.set(c.id, data.success ? { text: "Test sent. Check that it arrived." } : { text: data.error ?? `The test failed (${response.status}).`, isError: true });
      } catch (error) {
        testResults.set(c.id, { text: `The test failed: ${error.message}`, isError: true });
      }
      renderChannels(channels);
    });
    return el("li", { class: "channel" },
      el("div", { class: "name" }, c.name, " ", el("span", { class: "kind" }, CHANNEL_TYPE[c.type] ?? c.type)),
      button,
      el("div", { class: `detail${isError ? " error" : ""}` }, status),
      result ? el("div", { class: `detail${result.isError ? " error" : ""}` }, result.text) : null);
  }));
}

function renderEvents(events, filtered) {
  document.getElementById("events-count").textContent = `(${events.length}${events.length >= HISTORY_LIMIT ? "+" : ""})`;
  const list = document.getElementById("events");
  const none = document.getElementById("no-events");
  none.hidden = events.length > 0;
  none.textContent = filtered ? "Nothing matches these filters." : "No changes yet. Changes appear here after the second check of each provider.";
  const more = document.getElementById("history-more");
  more.hidden = events.length < HISTORY_LIMIT;
  more.textContent = `Showing the latest ${HISTORY_LIMIT}. Use the filters to look further back.`;
  list.replaceChildren(...events.map(e =>
    el("li", { class: "event" },
      timeEl(e.at, shortTime),
      el("span", { class: "src" }, e.sourceName),
      el("span", { class: "what" },
        `${EVENT_LABEL[e.kind] ?? e.kind}`,
        // Source events carry everything in the message; their title only repeats the label.
        e.kind === "SourceFailing" || e.kind === "SourceRecovered" ? null : [": ", link(e.url, e.title)],
        e.message ? el("span", {}, `. ${e.message}`) : null))));
}

// ---- data loading ------------------------------------------------------------

/** Shows or hides what this person may use. Returns false when they have to sign in first. */
async function checkAccess() {
  const response = await api("api/me", { headers: { Accept: "application/json" } });
  // Windows sign-in answers 401 when the browser can't or won't sign in.
  me = response.ok ? await response.json() : { mode: "windows", canView: false, canAdmin: false };

  document.body.classList.toggle("locked", !me.canView);
  document.getElementById("signin").hidden = me.canView;
  const mode = me.mode.toLowerCase();
  document.getElementById("login-form").hidden = mode !== "local";
  document.getElementById("signin-sso").hidden = mode !== "oidc" && mode !== "windows";
  document.getElementById("signin-proxy").hidden = mode !== "proxyheader";

  document.getElementById("refresh").hidden = !me.canAdmin;
  document.getElementById("add-section").hidden = !me.canAdmin;
  document.getElementById("settings-section").hidden = !me.canAdmin;
  if (!me.canAdmin) document.getElementById("channels-section").hidden = true;

  const who = document.getElementById("who");
  who.hidden = !me.user;
  who.textContent = me.user ?? "";
  document.getElementById("logout").hidden = !me.authenticated || mode === "proxyheader" || mode === "windows";
  document.getElementById("key-open").hidden = me.canAdmin || !me.adminKeyAccepted;

  // With anonymous viewing on, sign-in stays out of the way until someone asks for it.
  document.getElementById("signin-open").hidden = me.readOnly || !(me.canView && !me.authenticated && !me.canAdmin && (mode === "local" || mode === "oidc" || mode === "windows"));

  // A read-only copy explains what a full install adds; signing in would change nothing, so it isn't offered.
  document.getElementById("readonly-note").hidden = !me.readOnly;
  document.getElementById("readonly-download").hidden = !me.setupDownload;
  document.getElementById("no-sources-add").hidden = !me.canAdmin;
  const link = safeUrl(me.readOnlyLink);
  document.getElementById("readonly-more").hidden = !link;
  if (link) document.getElementById("readonly-link").href = link;
  return me.canView;
}

async function load() {
  try {
    if (!me.canView) return;
    const response = await api("api/dashboard", { headers: { Accept: "application/json" } });
    if (!response.ok) throw new Error(`The server returned ${response.status}.`);
    const data = await response.json();
    renderAnswer(data);
    renderIncidents(data.incidents);
    renderProviders(data.sources);
    renderHistorySources(data.sources);
    await loadTopAdvisories();
    await loadAdvisories();
    if (me.canAdmin) {
      const channels = await api("api/channels", { headers: { Accept: "application/json" } });
      if (channels.ok) renderChannels(await channels.json());
    }
    await loadHistory();
    document.getElementById("checked").textContent = `Updated ${shortTime.format(new Date(data.generatedAt))}`;
  } catch (error) {
    document.getElementById("checked").textContent = `Couldn't reach StatusRelay: ${error.message}`;
  }
}

document.getElementById("history-filters").addEventListener("change", () => {
  loadHistory().catch(error => {
    document.getElementById("checked").textContent = `Couldn't load the history: ${error.message}`;
  });
});

document.getElementById("advisory-filters").addEventListener("submit", event => event.preventDefault());
document.getElementById("advisory-filters").addEventListener("change", () => loadAdvisories());

document.getElementById("refresh").addEventListener("click", async event => {
  const button = event.currentTarget;
  button.disabled = true;
  button.textContent = "Checking…";
  try {
    await api("api/refresh", { method: "POST" });
    await new Promise(resolve => setTimeout(resolve, 4000));
    await load();
  } finally {
    button.disabled = false;
    button.textContent = "Check now";
  }
});

document.getElementById("detect-form").addEventListener("submit", async event => {
  event.preventDefault();
  const result = document.getElementById("detect-result");
  const button = event.currentTarget.querySelector("button");
  const url = document.getElementById("detect-url").value.trim();
  button.disabled = true;
  result.replaceChildren(el("p", { class: "muted" }, "Checking the page…"));
  try {
    const response = await api("api/detect", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ url }),
    });
    const data = await response.json().catch(() => ({}));
    if (!response.ok) {
      result.replaceChildren(el("p", { class: "error" }, data.error ?? data.detail ?? `The check failed (${response.status}).`));
    } else if (!data.success) {
      result.replaceChildren(el("p", { class: "error" }, data.explanation));
    } else {
      let config = data.config;
      const nameInput = el("input", { value: config.name ?? "", placeholder: "Name", "aria-label": "Provider name" });
      const status = el("p", { class: "muted", role: "status" });
      const add = el("button", { type: "button" }, "Add this provider");
      add.addEventListener("click", () => addDetectedProvider(config, nameInput, status));
      const snippet = el("pre", {}, JSON.stringify(config, null, 2));

      // A page with several feeds (Microsoft's) offers them as a list; each can be added in turn.
      const choices = data.choices ?? [];
      const picker = [];
      if (choices.length > 1) {
        const about = el("p", { class: "muted" }, choices[0].explanation);
        const select = el("select", { id: "detect-choice" },
          ...choices.map((choice, i) => el("option", { value: String(i) }, choice.name)));
        select.addEventListener("change", () => {
          const choice = choices[Number(select.value)];
          config = choice.config;
          nameInput.value = choice.name;
          about.textContent = choice.explanation;
          snippet.textContent = JSON.stringify(config, null, 2);
          status.textContent = "";
        });
        picker.push(el("label", { for: "detect-choice" }, "Which feed"), select, about);
      }

      result.replaceChildren(
        el("p", {}, data.explanation),
        ...picker,
        el("div", { class: "add-detected" }, nameInput, add),
        status,
        el("details", {},
          el("summary", {}, "Or add it to config/statusrelay.json yourself"),
          snippet));
    }
  } catch (error) {
    result.replaceChildren(el("p", { class: "error" }, `The check failed: ${error.message}`));
  } finally {
    button.disabled = false;
  }
});

document.getElementById("login-form").addEventListener("submit", async event => {
  event.preventDefault();
  const error = document.getElementById("signin-error");
  error.hidden = true;
  const response = await fetch("auth/login", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({
      username: document.getElementById("login-user").value,
      password: document.getElementById("login-password").value,
    }),
  });
  if (response.ok) {
    location.reload();
    return;
  }
  error.textContent = response.status === 429 ? "Too many attempts. Wait a minute and try again." : "That user name and password didn't match.";
  error.hidden = false;
});

document.getElementById("logout").addEventListener("click", async () => {
  await fetch("auth/logout", { method: "POST" });
  location.reload();
});

document.getElementById("signin-open").addEventListener("click", () => {
  const panel = document.getElementById("signin");
  panel.hidden = !panel.hidden;
});

document.getElementById("key-open").addEventListener("click", () => {
  const form = document.getElementById("key-form");
  form.hidden = !form.hidden;
});

document.getElementById("key-form").addEventListener("submit", event => {
  event.preventDefault();
  try { sessionStorage.setItem("adminKey", document.getElementById("key-value").value); } catch { /* the key then lasts for this page only */ }
  location.reload();
});

checkAccess().then(load);
setInterval(() => { if (!document.hidden) load(); }, REFRESH_MS);
document.addEventListener("visibilitychange", () => { if (!document.hidden) load(); });
