// StatusRelay help: the "?" buttons beside sections and settings, and what they say. Loads after app.js.
"use strict";

const SECTION_HELP = {
  "providers-title": "Each row is a vendor status page StatusRelay keeps an eye on. The colour shows the worst problem it has right now. Open a row to see its incidents, updates and components.",
  "add": "Paste a vendor's status page link. StatusRelay works out what kind of page it is and shows what it found, so you can check it before adding it.",
  "incidents-title": "Problems and maintenance happening right now, across all providers, worst first.",
  "upcoming-title": "Maintenance that providers have announced for later, soonest first.",
  "advisories-title": "Recent serious security vulnerabilities (CVEs) from NIST's NVD and CISA. \"Actively exploited\" means CISA knows of real attacks using it. Keywords set under Settings are pinned to the top. To be told about new ones, tick the security events on a notification channel.",
  "channels-title": "Where alerts are sent, and how sending is going for each. \"Send test\" sends a sample message so you can check it arrives. Add or change channels under Settings.",
  "settings-title": "Change providers, notification channels, connections and security advisories here, without editing files. Changes apply straight away. Entries from the config file are shown, but can only be changed in that file.",
  "events-title": "Everything StatusRelay has noticed: new incidents, updates, fixes, maintenance and more. Use the filters to narrow it down.",
  "settings-sources": "The status pages to watch. Each has a type, which says how to read it; \"Work it out from the address\" picks one for you.",
  "settings-channels": "Where alerts go: chat apps, email, phone push or any webhook. Each channel has its own rules for what it gets and when.",
  "settings-connections": "Sign-ins and servers that providers and channels share, so a password is only entered once. Email channels send through a mail server set up here. Email providers read from an IMAP mailbox set up here.",
  "settings-advisories": "Turns the security advisories section on or off, and decides what it shows and what can alert straight away.",
};

let helpCount = 0;

/** A "?" button and the explanation it shows and hides. The button goes beside a label; the text goes below. */
function helpToggle(text, topic) {
  const id = `help-${++helpCount}`;
  const panel = el("p", { class: "help-text", id, hidden: true }, text);
  const button = el("button", {
    type: "button",
    class: "help-toggle",
    "aria-expanded": "false",
    "aria-controls": id,
    "aria-label": topic ? `About ${topic}` : "Help",
    title: "Help",
  }, "?");
  button.addEventListener("click", event => {
    // Inside a section title, the click would otherwise open or close the section.
    event.preventDefault();
    event.stopPropagation();
    const opening = panel.hidden;
    panel.hidden = !opening;
    button.setAttribute("aria-expanded", String(opening));
    const fold = button.closest("details");
    if (opening && fold && !fold.open) fold.open = true;
  });
  return { button, panel };
}

/** Adds a help button to a heading, with its text below the heading (or below the section title, if it folds). */
function addSectionHelp(heading, text) {
  if (!heading || !text || heading.querySelector(".help-toggle")) return;
  const { button, panel } = helpToggle(text, heading.textContent.trim());
  heading.append(" ", button);
  const summary = heading.closest("summary");
  (summary ?? heading).after(panel);
}

for (const [id, text] of Object.entries(SECTION_HELP)) {
  if (!/^settings-(sources|channels|connections|advisories)$/.test(id)) addSectionHelp(document.getElementById(id), text);
}
