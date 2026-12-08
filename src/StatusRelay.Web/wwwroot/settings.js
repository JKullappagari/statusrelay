// StatusRelay settings: the admin screen. Loads after app.js and uses its helpers.
"use strict";

const MASK = "********";

// The settings worth a labelled box, per type. Anything else goes in "Other settings".
const SOURCE_FORMS = {
  auto: { label: "Work it out from the address", address: "Status page address" },
  statuspage: { label: "Atlassian Statuspage", address: "Status page address" },
  statusio: { label: "Status.io", address: "Status page address", fields: ["pageId"] },
  incidentio: { label: "incident.io", address: "Status page address", fields: ["widgetUrl"] },
  adminlabs: { label: "AdminLabs", address: "Status page address", fields: ["pageId"] },
  rss: { label: "RSS or Atom feed", address: "Feed address", fields: ["activeWindowHours"] },
  json: { label: "Any JSON feed", address: "Feed address", fields: ["itemsPath", "idPath", "titlePath", "statusPath", "closedStatuses", "impactPath", "updatedPath", "messagePath", "urlPath"], connection: true },
  azuredevops: { label: "Azure DevOps", address: "Address", hint: "https://status.dev.azure.com", fields: ["geographies"] },
  zendesk: { label: "Zendesk", address: "Address", hint: "https://status.zendesk.com" },
  microsoft365: { label: "Microsoft 365", address: "Link to open", hint: "https://admin.microsoft.com", connection: true },
  azureservicehealth: { label: "Azure Service Health", address: "Link to open", hint: "https://portal.azure.com", fields: ["subscriptions"], connection: true },
  httpprobe: { label: "Uptime check", address: "Address to check", fields: ["expectedStatus", "contains"], connection: true },
  pagechange: { label: "Watch a page for changes", address: "Page address", fields: ["selector", "startMarker", "endMarker", "ignore"] },
  inbound: { label: "Webhook from the provider", address: "Link to open", fields: ["token"], labels: { token: { label: "Secret in the webhook address", help: "Becomes part of the address the provider posts to, so only they can use it. Make it long and random." } } },
  email: { label: "Email from the provider", address: "Link to open", fields: ["from", "subject", "processedFolder"], connection: true, labels: { from: { label: "Sender contains", help: "Only read mail from senders containing this, such as vendor.com." } } },
};

const CHANNEL_FORMS = {
  teams: { label: "Microsoft Teams", address: "Workflows webhook address" },
  slack: { label: "Slack, Mattermost or Rocket.Chat", address: "Webhook address" },
  discord: { label: "Discord", address: "Webhook address" },
  googlechat: { label: "Google Chat", address: "Webhook address" },
  telegram: { label: "Telegram", fields: ["botToken", "chatId"] },
  ntfy: { label: "ntfy", address: "Topic address", fields: ["token"], labels: { token: { label: "Access token", optional: true, help: "Only for protected topics." } } },
  gotify: { label: "Gotify", address: "Server address", fields: ["token"], labels: { token: { label: "App token", help: "The token of the Gotify application to post as." } } },
  matrix: { label: "Matrix", address: "Homeserver address", fields: ["roomId", "accessToken"] },
  pagerduty: { label: "PagerDuty", fields: ["routingKey"] },
  webhook: { label: "Any webhook", address: "Address", fields: ["contentType", "signingSecret"] },
  apprise: { label: "Apprise", address: "Apprise server address", fields: ["key", "urls"], labels: { key: { label: "Config key", optional: true, help: "The saved Apprise config to use." } } },
  email: { label: "Email", fields: ["mailServer", "to", "from"], labels: { from: { label: "From address", optional: true, help: "Only if this channel should come from a different address than the mail server's." } } },
};

const CONNECTION_FORMS = {
  entra: { label: "Microsoft Entra app", fields: ["tenantId", "clientId", "clientSecret", "certificateFile", "certificatePassword", "scope"] },
  oauth2: { label: "OAuth 2.0 client", fields: ["tokenUrl", "clientId", "clientSecret", "scope"] },
  bearer: { label: "Bearer token", fields: ["token"] },
  apikey: { label: "API key", fields: ["key", "header"], labels: { key: { label: "API key" } } },
  basic: { label: "User name and password", fields: ["username", "password"] },
  smtp: { label: "Mail server for sending email (SMTP)", fields: ["host", "port", "security", "from", "username", "password", "oauthConnection"] },
  imap: { label: "IMAP mailbox, for reading vendor email", fields: ["host", "port", "security", "username", "password", "oauthConnection"], labels: { host: { label: "Mail server address", help: "The IMAP server, such as outlook.office365.com or imap.gmail.com." } } },
};

// Friendly names and help for settings. A form's own "labels" win, for names that mean something else there.
const FIELDS = {
  pageId: { label: "Page id", optional: true, help: "Only needed when the address doesn't show it. It's in the page's API links." },
  widgetUrl: { label: "Widget address", optional: true, help: "The page's widget link, which lists components. Without it, only incidents are read." },
  activeWindowHours: { label: "Treat items as current for (hours)", optional: true, help: "Feeds don't say when something is fixed, so items newer than this count as open. Default 24." },
  itemsPath: { label: "Path to the list of items", help: "Where the list is in the JSON, such as data.incidents." },
  idPath: { label: "Path to each item's id", optional: true },
  titlePath: { label: "Path to the title", optional: true },
  statusPath: { label: "Path to the status", optional: true },
  closedStatuses: { label: "Statuses that mean all is well", optional: true, help: "Comma-separated, such as Operational, Available. Items with these statuses are not shown. For feeds that list every service, working or not." },
  impactPath: { label: "Path to the severity", optional: true },
  updatedPath: { label: "Path to the last update time", optional: true },
  messagePath: { label: "Path to the latest message", optional: true },
  urlPath: { label: "Path to the item's link", optional: true },
  geographies: { label: "Regions", optional: true, help: "Comma-separated, such as US, EU. Leave empty for all." },
  subscriptions: { label: "Subscription ids", help: "Comma-separated Azure subscription ids to check." },
  expectedStatus: { label: "Expected status code", optional: true, help: "The HTTP status that means it's working. Default 200." },
  contains: { label: "Must contain text", optional: true, help: "Counts as down unless the page contains this text." },
  selector: { label: "Only this part of the page", optional: true, help: "A CSS selector, such as #status or .notice, so changes elsewhere on the page are ignored." },
  startMarker: { label: "Start after this text", optional: true, help: "Ignore everything on the page before this text." },
  endMarker: { label: "Stop at this text", optional: true, help: "Ignore everything on the page from this text on." },
  ignore: { label: "Ignore text matching", optional: true, help: "A pattern for text that changes on every visit, such as a date or counter." },
  token: { label: "Token", help: "A secret that proves the sender is allowed." },
  subject: { label: "Subject contains", optional: true, help: "Only read mail whose subject contains this." },
  processedFolder: { label: "Move read mail to folder", optional: true, help: "So each message is only read once. Default \"StatusRelay\"." },
  botToken: { label: "Bot token", help: "From @BotFather when you create the bot." },
  chatId: { label: "Chat id", help: "The chat, group or channel to post to." },
  roomId: { label: "Room id", help: "Such as !abc123:matrix.org." },
  accessToken: { label: "Access token", help: "A token for the account that posts." },
  routingKey: { label: "Integration key", help: "The Events API v2 key of the PagerDuty service." },
  contentType: { label: "Content type", optional: true, help: "Default application/json." },
  signingSecret: { label: "Signing secret", optional: true, help: "If set, each message carries an X-StatusRelay-Signature header so the receiver can check it came from StatusRelay. Share the same secret with the receiver." },
  key: { label: "Key" },
  urls: { label: "Apprise addresses", optional: true, help: "Apprise URLs to send to, when the Apprise server has no saved config for this key." },
  mailServer: { label: "Mail server", help: "The server that sends the email. Set it up once under Connections, with its address and sign-in. Then each email channel only needs who to send to." },
  to: { label: "Send to", help: "Email addresses, comma-separated." },
  from: { label: "From address", help: "The address messages come from. Most mail servers only accept one the sign-in may use." },
  host: { label: "Server address", help: "Such as smtp.office365.com, smtp.gmail.com or your company's mail relay." },
  port: { label: "Port", optional: true, help: "Usually 587, or 465 for TLS from the start. IMAP is usually 993." },
  security: { label: "Encryption", optional: true, choices: [["", "Automatic"], ["starttls", "STARTTLS"], ["tls", "TLS from the start"], ["none", "None (only inside a trusted network)"]] },
  username: { label: "Sign-in name", optional: true, help: "Only if the server needs a sign-in. Usually a full email address." },
  password: { label: "Password", optional: true, help: "Or an app password. Leave empty when using OAuth below." },
  oauthConnection: { label: "Sign in with", optional: true, help: "An Entra or OAuth connection, for servers that don't accept passwords, such as Microsoft 365 and Gmail." },
  tenantId: { label: "Tenant id", help: "Your directory (tenant) id, from the app registration's overview." },
  clientId: { label: "Client id", help: "The application (client) id." },
  clientSecret: { label: "Client secret", optional: true, help: "Or use a certificate instead." },
  certificateFile: { label: "Certificate file", optional: true, help: "Path to a .pfx file, instead of a client secret." },
  certificatePassword: { label: "Certificate password", optional: true },
  scope: { label: "Scope", optional: true, help: "Usually filled in for you." },
  tokenUrl: { label: "Token address" },
  header: { label: "Header name", optional: true, help: "Default X-API-Key." },
};

// Lists that come from other settings, such as which mail servers exist.
const CONNECTION_CHOICES = {
  mailServer: ["smtp"],
  oauthConnection: ["entra", "oauth2"],
};

function fieldMeta(form, key) {
  return { label: key, ...FIELDS[key], ...form.labels?.[key] };
}

// What a channel can be sent, in the order shown. DEFAULT mirrors the server's list for a channel that names none.
const CHANNEL_EVENTS = [
  ["IncidentOpened", "New incidents"],
  ["IncidentUpdated", "Incident updates"],
  ["IncidentResolved", "Resolved incidents"],
  ["MaintenanceScheduled", "Maintenance scheduled"],
  ["MaintenanceStarted", "Maintenance started"],
  ["MaintenanceCompleted", "Maintenance completed"],
  ["ComponentChanged", "Component changes (can be many a day)"],
  ["SourceFailing", "A provider can't be read"],
  ["SourceRecovered", "A provider can be read again"],
  ["PageChanged", "A watched page changed"],
  ["AdvisoryAlert", "Security alerts: actively exploited, or Critical and matching a keyword"],
  ["AdvisoryDigest", "Daily security digest"],
];
const DEFAULT_EVENTS = ["IncidentOpened", "IncidentUpdated", "IncidentResolved", "SourceFailing", "SourceRecovered", "PageChanged"];

// Mirrors the server's rule, only to choose a password box. The server decides what is really secret.
const looksSecret = name => /password|secret|token|key|url|authorization|username|credential/i.test(name) && !/^keyword/i.test(name);

const KINDS = {
  sources: { title: "Providers", one: "provider", typeField: "Type", forms: SOURCE_FORMS, typesFrom: "sourceTypes", extraTypes: ["auto", "inbound"], describe: i => SOURCE_FORMS[i.type]?.label ?? i.type },
  channels: { title: "Notification channels", one: "channel", typeField: "Type", forms: CHANNEL_FORMS, typesFrom: "channelTypes", describe: i => CHANNEL_FORMS[i.type]?.label ?? i.type },
  connections: { title: "Connections", one: "connection", typeField: "Kind", forms: CONNECTION_FORMS, typesFrom: "connectionKinds", describe: i => CONNECTION_FORMS[i.kind]?.label ?? i.kind },
};

let settingsConfig = null;

async function loadSettings() {
  const response = await api("api/admin/config", { headers: { Accept: "application/json" } });
  if (!response.ok) return;
  settingsConfig = await response.json();
  renderSettings();
}

async function sendSetting(method, path, body) {
  const response = await api(path, {
    method,
    headers: { "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const data = await response.json().catch(() => ({}));
  if (!response.ok) throw new Error(data.error ?? `The server replied ${response.status}.`);
  return data;
}

function renderSettings() {
  const warning = document.getElementById("settings-warning");
  warning.hidden = !settingsConfig.openToEveryone && !settingsConfig.problem;
  warning.textContent = settingsConfig.problem
    ?? "Anyone who can reach this page can change these settings. Set an admin key or turn on sign-in unless this network is trusted.";

  document.getElementById("settings-lists").replaceChildren(...Object.entries(KINDS).map(([kind, info]) => {
    const items = settingsConfig[kind];
    const { heading, panel: help } = settingsHeading(info.title, `settings-${kind}`);
    const panel = el("div", { class: "settings-group", id: `settings-${kind}` },
      el("div", { class: "settings-head" },
        heading,
        addButton(kind, info)),
      help,
      el("div", { class: "settings-form-slot" }),
      items.length
        ? el("ul", { class: "settings-list" }, items.map(entry => settingsRow(kind, info, entry)))
        : el("p", { class: "muted" }, `No ${info.title.toLowerCase()} yet.`));
    return panel;
  }), advisorySettings());
}

/** Security advisories: one set of settings rather than a list, so the form is always open. */
function advisorySettings() {
  const { managed, item } = settingsConfig.advisories;
  const check = (on, label) => {
    const box = el("input", { type: "checkbox" });
    box.checked = !!on;
    return [box, el("label", { class: "check" }, box, " ", label)];
  };
  const [enabled, enabledLabel] = check(item.enabled, "Turned on");
  const keyHelp = "A free key from nvd.nist.gov lets StatusRelay ask NVD more often. Not needed for normal use.";
  const [high, highLabel] = check(item.includeHigh, "Also show High severity (NVD publishes many a day)");
  const [microsoft, microsoftLabel] = check(item.includeMicrosoft, "Also read Microsoft security updates");
  const keywords = el("input", { value: (item.keywords ?? []).join(", "), placeholder: "PHP, Node.js, OpenSSL, Windows, .NET" });
  const days = el("input", { type: "number", min: 1, max: 120, value: item.maxAgeDays ?? 7 });
  const vendorScores = el("select", {},
    el("option", { value: "All" }, "Use them for everything"),
    el("option", { value: "Keywords" }, "Use them only for keyword matches"),
    el("option", { value: "Off" }, "Wait for NVD's own score"));
  vendorScores.value = item.vendorScores ?? "All";
  const hour = el("input", { type: "number", min: 0, max: 23, value: item.digestHourUtc ?? 8 });
  const key = el("input", { type: "password", value: item.nvdApiKey ?? "", autocomplete: "off", placeholder: "Optional, free from nvd.nist.gov" });
  const error = el("p", { class: "error", role: "alert", hidden: true });
  const done = el("span", { class: "muted", role: "status" });
  const save = el("button", { type: "submit" }, "Save");

  const actions = [save];
  if (managed) {
    const reset = el("button", { type: "button", class: "quiet" }, "Use the config file instead");
    reset.addEventListener("click", async () => {
      if (!confirm("Forget these settings and go back to what the config file says?")) return;
      try {
        await sendSetting("DELETE", "api/admin/advisories");
        await loadSettings();
        await load();
      } catch (failure) {
        error.textContent = failure.message;
        error.hidden = false;
      }
    });
    actions.push(reset);
  }
  actions.push(done);

  const form = el("form", { class: "settings-form" },
    enabledLabel,
    field("Keywords (comma-separated)", keywords, "Advisories mentioning one of these, such as PHP or OpenSSL, are pinned to the top. A Critical one also sends an alert straight away. Plain text matching.", true),
    highLabel,
    microsoftLabel,
    field("Keep advisories for (days)", days, "Older ones are hidden and removed. 7 by default."),
    field("Scores from the reporting vendor", vendorScores, "A new CVE usually has only the score given by the vendor that reported it until NVD scores it, which can take weeks. Using them shows new CVEs straight away, about ten times as many as NVD's own scores alone. Changing this records the CVEs it adds without alerting on them."),
    field("Send the daily digest at (hour, UTC)", hour, "The digest lists everything that didn't alert straight away, once a day. 8 is 08:00 UTC."),
    field("NVD API key", key, keyHelp, true),
    el("p", { class: "muted" }, managed
      ? "Saved here. These replace the Advisories section of the config file."
      : "Now coming from the config file. Saving here replaces that section."),
    error,
    el("div", { class: "settings-actions" }, actions));

  form.addEventListener("submit", async event => {
    event.preventDefault();
    error.hidden = true;
    done.textContent = "";
    save.disabled = true;
    try {
      await sendSetting("PUT", "api/admin/advisories", {
        ...item,
        enabled: enabled.checked,
        includeHigh: high.checked,
        includeMicrosoft: microsoft.checked,
        keywords: keywords.value.split(",").map(s => s.trim()).filter(Boolean),
        maxAgeDays: Number(days.value),
        vendorScores: vendorScores.value,
        digestHourUtc: Number(hour.value),
        nvdApiKey: key.value.trim() || null,
      });
      await loadSettings();
      await load();
      const status = document.querySelector("#settings-advisories .settings-actions .muted");
      if (status) status.textContent = enabled.checked ? "Saved. The first check runs within a minute." : "Saved.";
    } catch (failure) {
      error.textContent = failure.message;
      error.hidden = false;
      save.disabled = false;
    }
  });

  const { heading, panel: help } = settingsHeading("Security advisories", "settings-advisories");
  return el("div", { class: "settings-group", id: "settings-advisories" },
    el("div", { class: "settings-head" }, heading),
    help,
    el("p", { class: "muted" }, "New Critical vulnerabilities from NVD, and everything CISA lists as actively exploited. To be told about them, tick the security events on a notification channel."),
    form);
}

function addButton(kind, info) {
  const button = el("button", { type: "button", class: "quiet" }, `Add ${info.one}`);
  button.addEventListener("click", () => openForm(kind, null));
  return button;
}

function settingsRow(kind, info, { managed, item }) {
  const actions = [];
  if (managed) {
    const edit = el("button", { type: "button", class: "quiet" }, "Edit");
    edit.addEventListener("click", () => openForm(kind, item));
    const remove = el("button", { type: "button", class: "quiet" }, "Remove");
    remove.addEventListener("click", async () => {
      if (!confirm(`Remove ${item.name || item.id}?`)) return;
      try {
        await sendSetting("DELETE", `api/admin/${kind}/${encodeURIComponent(item.id)}`);
        await loadSettings();
        await load();
      } catch (error) {
        showRowError(kind, error.message);
      }
    });
    actions.push(edit, remove);
  } else {
    actions.push(el("span", { class: "muted" }, "From the config file"));
  }
  return el("li", { class: "settings-row" },
    el("div", {},
      el("span", { class: "name" }, item.name || item.id),
      " ",
      el("span", { class: "kind" }, info.describe(item)),
      item.enabled === false ? el("span", { class: "kind" }, " · Turned off") : null),
    el("div", { class: "settings-actions" }, actions));
}

function showRowError(kind, message) {
  const slot = document.querySelector(`#settings-${kind} .settings-form-slot`);
  slot.replaceChildren(el("p", { class: "error" }, message));
}

let fieldCount = 0;

/** A labelled control, with "(optional)" and a help button when there's something to explain. */
function field(label, control, help, optional) {
  const id = control.id || (control.id = `setting-${++fieldCount}`);
  const toggle = help ? helpToggle(help, label) : null;
  return el("div", { class: "settings-field" },
    el("div", { class: "field-head" },
      el("label", { for: id }, label, optional ? el("span", { class: "optional" }, " (optional)") : null),
      toggle?.button),
    control,
    toggle?.panel);
}

function settingsHeading(title, helpKey) {
  const heading = el("h3", {}, title);
  const toggle = helpToggle(SECTION_HELP[helpKey], title);
  heading.append(" ", toggle.button);
  return { heading, panel: toggle.panel };
}

/** One form for all three kinds: starts from the item, so anything not shown here (such as templates) is kept. */
function openForm(kind, item) {
  const info = KINDS[kind];
  const slot = document.querySelector(`#settings-${kind} .settings-form-slot`);
  const isNew = item === null;
  const current = item ? structuredClone(item) : { settings: {} };
  const known = [...settingsConfig[info.typesFrom], ...(info.extraTypes ?? [])];
  const types = [...new Set(known)].filter(t => info.forms[t] || !isNew);
  const typeKey = info.typeField.toLowerCase();

  const name = el("input", { value: current.name ?? "", required: true, autocomplete: "off" });
  const type = el("select", { disabled: !isNew }, types.map(t => el("option", { value: t }, info.forms[t]?.label ?? t)));
  type.value = current[typeKey] ?? types[0];
  const dynamic = el("div", {});
  const error = el("p", { class: "error", role: "alert", hidden: true });

  const inputs = {};
  let address = null;
  let connection = null;
  let other = null;
  let rules = {};

  function draw() {
    const form = info.forms[type.value] ?? {};
    const parts = [];
    Object.keys(inputs).forEach(k => delete inputs[k]);
    address = null;
    connection = null;
    rules = {};

    if (form.address) {
      address = el("input", { value: current.url ?? "", type: kind === "channels" ? "password" : "text", placeholder: form.hint ?? "https://", autocomplete: "off" });
      parts.push(field(form.address, address));
    }
    for (const key of form.fields ?? []) {
      const meta = fieldMeta(form, key);
      const value = current.settings?.[key] ?? "";
      const kinds = CONNECTION_CHOICES[key];
      if (meta.choices || kinds) {
        const choices = meta.choices ?? [
          ["", key === "mailServer" ? "Pick a mail server" : "None"],
          ...settingsConfig.connections.filter(c => kinds.includes(c.item.kind)).map(c => [c.item.id, c.item.name || c.item.id]),
        ];
        if (value && !choices.some(([v]) => v === value)) choices.push([value, value]);
        inputs[key] = el("select", {}, choices.map(([v, text]) => el("option", { value: v }, text)));
        inputs[key].value = value;
      } else {
        inputs[key] = el("input", { value, type: looksSecret(key) ? "password" : "text", autocomplete: "off" });
      }
      parts.push(field(meta.label, inputs[key], meta.help, meta.optional));
      if (key === "mailServer" && !settingsConfig.connections.some(c => c.item.kind === "smtp")) {
        parts.push(el("p", { class: "muted" }, "There's no mail server yet. Add one under Connections → Add connection → Mail server, then come back."));
      }
    }
    if (form.connection) {
      connection = el("select", {},
        el("option", { value: "" }, "None"),
        settingsConfig.connections.map(c => el("option", { value: c.item.id }, c.item.name || c.item.id)));
      connection.value = current.connection ?? "";
      parts.push(field("Connection", connection, "Saved sign-in details for this provider, if it needs them. Set them up under Connections.", true));
    }

    if (kind === "channels") {
      rules.minimumImpact = el("select", {},
        el("option", { value: "" }, "Any severity"),
        el("option", { value: "Maintenance" }, "Maintenance or worse"),
        el("option", { value: "Degraded" }, "Degraded or worse"),
        el("option", { value: "PartialOutage" }, "Partial outage or worse"),
        el("option", { value: "MajorOutage" }, "Major outage"));
      rules.minimumImpact.value = current.minimumImpact ?? "";
      rules.sources = el("input", { value: (current.sources ?? []).join(", "), placeholder: "All providers" });
      const chosen = new Set(current.events?.length ? current.events.map(e => e.toLowerCase()) : DEFAULT_EVENTS.map(e => e.toLowerCase()));
      rules.events = CHANNEL_EVENTS.map(([value, label]) => {
        const box = el("input", { type: "checkbox", value });
        box.checked = chosen.has(value.toLowerCase());
        return el("label", { class: "check" }, box, " ", label);
      });
      rules.quietStart = el("input", { value: current.quietHours?.start ?? "", placeholder: "22:00" });
      rules.quietEnd = el("input", { value: current.quietHours?.end ?? "", placeholder: "07:00" });
      rules.quietZone = el("input", { value: current.quietHours?.timeZone ?? "", placeholder: "UTC" });
      rules.title = el("input", { value: current.title ?? "", placeholder: "Default, such as {source}: {title}" });
      rules.body = el("textarea", { rows: 3, placeholder: "Default. Can use {source} {title} {event} {status} {severity} {components} {message} {url} {dashboard} {time}" }, current.body ?? "");
      const eventsHelp = helpToggle("What this channel is told about. The ticked ones to start with are the usual set. Security events only arrive when security advisories are turned on.", "these events");
      parts.push(
        field("Lowest severity", rules.minimumImpact, "Incidents less serious than this aren't sent. Problems reading a provider and security events are always sent.", true),
        field("Only these providers (comma-separated)", rules.sources, "Leave empty for all. Doesn't affect security events.", true),
        el("fieldset", { class: "settings-events" }, el("legend", {}, "Send these events ", eventsHelp.button), eventsHelp.panel, rules.events),
        field("Quiet hours start", rules.quietStart, "During quiet hours, messages are held and sent together when they end. Set a start and an end, such as 22:00 and 07:00.", true),
        field("Quiet hours end", rules.quietEnd, null, true),
        field("Quiet hours time zone", rules.quietZone, "Such as Europe/London, Asia/Kolkata or UTC. Windows names work too.", true),
        field("Message title", rules.title, "Leave empty for the default. Can use {source}, {title}, {status} and {severity}.", true),
        field("Message body", rules.body, null, true));
    }
    if (kind === "sources") {
      rules.components = el("input", { value: (current.components ?? []).join(", "), placeholder: "All components" });
      rules.interval = el("input", { value: current.pollInterval ?? "", placeholder: "Default, such as 00:05:00" });
      parts.push(
        field("Only these components (comma-separated)", rules.components, "Leave empty to watch the whole page. Names only need to contain the text, so \"API\" matches \"Public API\".", true),
        field("How often to check", rules.interval, "As hours:minutes:seconds. Leave empty for the default of 5 minutes.", true));
    }

    const listed = new Set(form.fields ?? []);
    const rest = Object.entries(current.settings ?? {}).filter(([k]) => !listed.has(k)).map(([k, v]) => `${k}=${v}`).join("\n");
    other = el("textarea", { rows: 2, placeholder: "name=value, one per line" }, rest);
    parts.push(field("Other settings", other, "Anything without its own box, one name=value per line. Rarely needed.", true));
    dynamic.replaceChildren(...parts);
  }

  type.addEventListener("change", () => {
    current.settings = {};
    current.url = "";
    draw();
  });
  draw();

  const enabled = el("input", { type: "checkbox" });
  enabled.checked = current.enabled !== false;
  const save = el("button", { type: "submit" }, isNew ? `Add ${info.one}` : "Save");
  const cancel = el("button", { type: "button", class: "quiet" }, "Cancel");
  cancel.addEventListener("click", () => slot.replaceChildren());

  const form = el("form", { class: "settings-form" },
    field("Name", name),
    field(info.typeField === "Kind" ? "Kind" : "Type", type),
    dynamic,
    kind === "connections" ? null : el("label", { class: "check" }, enabled, " Turned on"),
    error,
    el("div", { class: "settings-actions" }, save, cancel));

  form.addEventListener("submit", async event => {
    event.preventDefault();
    error.hidden = true;

    const settings = {};
    for (const line of other.value.split("\n")) {
      const at = line.indexOf("=");
      if (at > 0) settings[line.slice(0, at).trim()] = line.slice(at + 1).trim();
    }
    for (const [key, input] of Object.entries(inputs)) {
      if (input.value.trim()) settings[key] = input.value.trim();
    }
    const list = text => text.split(",").map(s => s.trim()).filter(Boolean);

    const body = { ...current, name: name.value.trim(), settings };
    body[typeKey] = type.value;
    if (kind !== "connections") {
      body.enabled = enabled.checked;
      body.url = address ? address.value.trim() : "";
    }
    if (kind === "sources") {
      body.connection = connection?.value || null;
      body.components = list(rules.components.value);
      body.pollInterval = rules.interval.value.trim() || null;
    }
    if (kind === "channels") {
      body.minimumImpact = rules.minimumImpact.value || null;
      body.sources = list(rules.sources.value);
      const events = rules.events.map(label => label.querySelector("input")).filter(box => box.checked).map(box => box.value);
      if (events.length === 0) {
        error.textContent = "Pick at least one kind of event to send.";
        error.hidden = false;
        return;
      }
      // Exactly the usual set is saved as "the usual", so the channel follows any future change to it.
      const usual = events.length === DEFAULT_EVENTS.length && DEFAULT_EVENTS.every(e => events.includes(e));
      body.events = usual ? [] : events;
      const start = rules.quietStart.value.trim();
      const end = rules.quietEnd.value.trim();
      body.title = rules.title.value.trim() || null;
      body.body = rules.body.value.trim() || null;
      body.quietHours = start || end ? { ...(current.quietHours ?? {}), start, end, timeZone: rules.quietZone.value.trim() || null } : null;
    }

    save.disabled = true;
    try {
      await sendSetting(isNew ? "POST" : "PUT", isNew ? `api/admin/${kind}` : `api/admin/${kind}/${encodeURIComponent(item.id)}`, body);
      await loadSettings();
      await load();
    } catch (failure) {
      error.textContent = failure.message;
      error.hidden = false;
      save.disabled = false;
    }
  });

  slot.replaceChildren(form);
  name.focus();
}

/** The "Add a provider" helper's last step: add what it found, without touching a file. */
async function addDetectedProvider(config, nameInput, status) {
  try {
    const name = nameInput.value.trim();
    await sendSetting("POST", "api/admin/sources", { ...config, name, settings: config.settings ?? {} });
    status.className = "muted";
    status.textContent = `${name} was added. Its first check is on the way.`;
    if (settingsConfig) await loadSettings();
    await api("api/refresh", { method: "POST" });
    setTimeout(load, 4000);
  } catch (error) {
    status.className = "error";
    status.textContent = error.message;
  }
}

document.getElementById("settings-fold").addEventListener("toggle", event => {
  if (event.target.open) loadSettings();
});
