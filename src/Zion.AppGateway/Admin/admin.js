import { createEditor } from "/gateway/admin/editor.js";
import { createAudit } from "/gateway/admin/audit.js";
import { createRequests } from "/gateway/admin/requests.js";
import { createBackup } from "/gateway/admin/backup.js";
"use strict";

const BASE = "/gateway/admin", root = document.getElementById("app");
const VIEWS = [["overview", "Overview"], ["services", "Services"], ["routes", "Routes & redirects"], ["clients", "API clients"], ["requests", "Requests"], ["versions", "Versions"], ["audit", "Audit log"], ["changes", "Changes"]];
const ENVS = [["all", "All"], ["dev", "dev"], ["qa", "qa"]];
let key = null, data = null, authed = false, fatal = null, signinError = "", pendingFocus = null;
let view = readView(), filter = "", env = "all", showServiceRoutes = false, updatedAt = null, lastFetchAt = 0, stale = false, loading = false;
let theme = readTheme();
applyTheme(theme);
let vstate = { data: null, error: null, loading: false }, fileState = {}, openVersion = null, openDetails = new Set(), session = 0, submitSeq = 0;

// The choice made with the button, or else the setting of the computer, like on the status and error pages.
function readTheme() {
  let saved = null;
  try { saved = localStorage.getItem("zion-gw-theme"); } catch (e) { /* ignore */ }
  return saved === "light" || saved === "dark" ? saved : matchMedia("(prefers-color-scheme: light)").matches ? "light" : "dark";
}
function applyTheme(t) { document.documentElement.setAttribute("data-theme", t); }
function toggleTheme() {
  theme = theme === "light" ? "dark" : "light";
  applyTheme(theme);
  try { localStorage.setItem("zion-gw-theme", theme); } catch (e) { /* ignore */ }
  pendingFocus = "theme";
  render();
}
function svgEl(tag, attrs) {
  const el = document.createElementNS("http://www.w3.org/2000/svg", tag);
  if (attrs) for (const [k, v] of Object.entries(attrs)) el.setAttribute(k, String(v));
  return el;
}
function icon(nodes, viewBox) {
  const s = svgEl("svg", { viewBox: viewBox || "0 0 24 24", fill: "none", stroke: "currentColor", "stroke-width": 2, "stroke-linecap": "round", "stroke-linejoin": "round", "aria-hidden": "true" });
  for (const [tag, attrs] of nodes) s.appendChild(svgEl(tag, attrs));
  return s;
}
function brandLogo(large) {
  return h("img", { class: large ? "brand-logo lg" : "brand-logo", src: document.getElementById("logo").href, alt: "" });
}
const NAV_ICONS = {
  overview: () => icon([["rect", { x: 3, y: 3, width: 7, height: 7, rx: 1 }], ["rect", { x: 14, y: 3, width: 7, height: 7, rx: 1 }], ["rect", { x: 14, y: 14, width: 7, height: 7, rx: 1 }], ["rect", { x: 3, y: 14, width: 7, height: 7, rx: 1 }]]),
  services: () => icon([["path", { d: "M12 2L2 7l10 5 10-5-10-5z" }], ["path", { d: "M2 17l10 5 10-5" }], ["path", { d: "M2 12l10 5 10-5" }]]),
  routes: () => icon([["circle", { cx: 6, cy: 6, r: 3 }], ["circle", { cx: 18, cy: 18, r: 3 }], ["path", { d: "M8.6 8.6L15.4 15.4" }], ["circle", { cx: 18, cy: 6, r: 3 }], ["path", { d: "M8.6 6H15" }]]),
  clients: () => icon([["path", { d: "M21 2l-2 2m-7.61 7.61a5.5 5.5 0 1 1-7.778 7.778 5.5 5.5 0 0 1 7.777-7.777zm0 0L15.5 7.5m0 0l3 3L22 7l-3-3m-3.5 3.5L19 4" }]]),
  requests: () => icon([["polyline", { points: "22 12 18 12 15 21 9 3 6 12 2 12" }]]),
  versions: () => icon([["path", { d: "M12 20V10" }], ["path", { d: "M18 20V4" }], ["path", { d: "M6 20v-4" }]]),
  audit: () => icon([["path", { d: "M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8z" }], ["polyline", { points: "14 2 14 8 20 8" }], ["line", { x1: 16, y1: 13, x2: 8, y2: 13 }], ["line", { x1: 16, y1: 17, x2: 8, y2: 17 }]]),
  changes: () => icon([["path", { d: "M11 4H4a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2v-7" }], ["path", { d: "M18.5 2.5a2.121 2.121 0 0 1 3 3L12 15l-4 1 1-4 9.5-9.5z" }]])
};
function themeIcon() {
  if (theme === "light") return icon([["path", { d: "M21 12.79A9 9 0 1 1 11.21 3 7 7 0 0 0 21 12.79z" }]]);
  return icon([["circle", { cx: 12, cy: 12, r: 5 }], ["line", { x1: 12, y1: 1, x2: 12, y2: 3 }], ["line", { x1: 12, y1: 21, x2: 12, y2: 23 }], ["line", { x1: 4.22, y1: 4.22, x2: 5.64, y2: 5.64 }], ["line", { x1: 18.36, y1: 18.36, x2: 19.78, y2: 19.78 }], ["line", { x1: 1, y1: 12, x2: 3, y2: 12 }], ["line", { x1: 21, y1: 12, x2: 23, y2: 12 }], ["line", { x1: 4.22, y1: 19.78, x2: 5.64, y2: 18.36 }], ["line", { x1: 18.36, y1: 5.64, x2: 19.78, y2: 4.22 }]]);
}
function refreshIcon() {
  return icon([["polyline", { points: "23 4 23 10 17 10" }], ["path", { d: "M20.49 15a9 9 0 1 1-2.12-9.36L23 10" }]]);
}

function readView() { const v = location.hash.replace(/^#/, ""); return VIEWS.some(([id]) => id === v) ? v : "overview"; }
function activeView() { return view === "changes" && !editor.isOn() ? "overview" : view; }
function viewTitle() { return VIEWS.find(([id]) => id === activeView())[1]; }

function h(tag, props, ...kids) {
  const el = document.createElement(tag);
  if (props) for (const [k, v] of Object.entries(props)) {
    if (v == null || v === false) continue;
    if (k === "class") el.className = v;
    else if (k === "text") el.textContent = v;
    else if (k.startsWith("on") && typeof v === "function") el.addEventListener(k.slice(2).toLowerCase(), v);
    else el.setAttribute(k, v === true ? "" : String(v));
  }
  for (const kid of kids.flat(Infinity)) {
    if (kid == null || kid === false) continue;
    el.append(kid instanceof Node ? kid : document.createTextNode(String(kid)));
  }
  return el;
}

function snapshotTime(body) { const d = new Date(body && body.now ? body.now : Date.now()); return Number.isNaN(d.getTime()) ? new Date() : d; }
function fmtTime(x) { const d = x instanceof Date ? x : new Date(x); return Number.isNaN(d.getTime()) ? "-" : d.toLocaleTimeString("en-GB", { hour12: false }); }
function fmtDate(x) { const d = new Date(x); return Number.isNaN(d.getTime()) ? "-" : d.toLocaleString("en-GB", { dateStyle: "medium", timeStyle: "medium" }); }
function count(n, one, many) { return n + " " + (n === 1 ? one : many); }
function fmtP95(v) { if (v == null || Number.isNaN(Number(v))) return "-"; const n = Number(v); return n < 1 ? "<1 ms" : n < 1000 ? Math.round(n) + " ms" : (n / 1000).toFixed(1) + " s"; }
function agg(rows) {
  let requests = 0, failed = 0, top = null;
  for (const t of rows) { requests += t.requests || 0; failed += t.failed || 0; if (!top || t.requests > top.requests) top = t; }
  return { requests, failed, p95: top ? top.p95 : null };
}
function trafficOf(ids) { return (data.traffic || []).filter(t => ids.includes(t.route)); }
function routeById(id) { return id ? ((data.routes || []).find(r => r.id === id) || null) : null; }
function clusterById(id) { return id ? ((data.clusters || []).find(c => c.id === id) || null) : null; }
function svcRouteIds(s) { const ids = []; for (const e of ["dev", "qa"]) if (s.routes && s.routes[e]) ids.push(s.routes[e]); return ids; }
function matches(...parts) { const term = filter.trim().toLowerCase(); return !term || parts.join(" ").toLowerCase().includes(term); }
function envMatch(v) { return env === "all" || v == null || v === "both" || v === env; }
function redirectEnv(d) {
  const hosts = data.hosts || {};
  if (d.host) return d.host === hosts.dev ? "dev" : d.host === hosts.qa ? "qa" : "both";
  return d.path.startsWith("/dev/") ? "dev" : d.path.startsWith("/qa/") ? "qa" : "both";
}
function pathCut(p) { const s = String(p || ""), tail = "/{**catch-all}"; return s.endsWith(tail) ? s.slice(0, -tail.length) + "/…" : s; }

function badgesFor(r) {
  if (!r) return [];
  const out = [], cl = r.cluster ? clusterById(r.cluster) : null;
  if (r.disabled) out.push("Turned off");
  if (r.token && r.token !== "no") out.push("Token");
  if (r.apiKey && r.apiKey !== "no") out.push("API key");
  if (r.cors) out.push("CORS " + r.cors);
  if (r.cacheSeconds != null) out.push("Cache " + r.cacheSeconds + " s");
  if (r.split) out.push("Split " + r.split.percent + "% to " + r.split.cluster);
  if (r.keepPrefix) out.push("Full path");
  if (cl && cl.sticky) out.push("Sticky");
  if (cl && cl.healthChecks) out.push("Health checks");
  return out;
}
function badgeList(dev, qa) {
  const a = dev ? badgesFor(dev) : [], b = qa ? badgesFor(qa) : [], out = [];
  for (const x of a) out.push(b.includes(x) ? x : x + " (dev)");
  for (const x of b) if (!a.includes(x)) out.push(x + " (qa)");
  return out;
}
function badgeClass(t) {
  if (t.startsWith("Turned off")) return "badge badge-red";
  if (t.startsWith("Token") || t.startsWith("CORS")) return "badge badge-blue";
  if (t.startsWith("API key") || t.startsWith("Split")) return "badge badge-amber";
  if (t.startsWith("Cache")) return "badge badge-purple";
  return "badge";
}
function rulesTd(labels) {
  const td = h("td");
  if (labels.length) td.append(h("div", { class: "badges" }, ...labels.map(t => h("span", { class: badgeClass(t), text: t }))));
  return td;
}
function backendRow(b) {
  const label = b.health === "healthy" ? "Healthy" : b.health === "unhealthy" ? "Unhealthy" : "Not used yet";
  const cls = b.health === "healthy" ? "healthy" : b.health === "unhealthy" ? "unhealthy" : "unknown";
  return h("div", { class: "backend" },
    h("span", { class: "dot " + cls, title: label, "aria-hidden": "true" }),
    h("span", { class: "sr-only", text: label }), h("span", { class: "addr", text: b.address }));
}
function backendCell(r) {
  const td = h("td");
  if (!r) { td.append(h("span", { class: "muted", text: "not there" })); return td; }
  const cl = r.cluster ? clusterById(r.cluster) : null;
  if (cl && cl.backends) for (const b of cl.backends) td.append(backendRow(b));
  if (r.mock) td.append(h("div", { class: "backend", text: "Mock: " + r.mock }));
  if (!td.childNodes.length) td.append(h("span", { class: "muted", text: "-" }));
  if (r.url && typeof r.url === "string" && r.url.startsWith("/")) {
    td.append(h("a", { class: "open-link", href: r.url, target: "_blank", rel: "noopener noreferrer", "data-focus": "open-" + r.id, text: "Open" }));
  }
  return td;
}
function th(text, numeric) { return h("th", { scope: "col", class: numeric ? "num" : null, text }); }
function emptyRow(cols, text) { return h("tr", {}, h("td", { class: "empty", colspan: cols, text })); }
function wrapTable(table) { return h("div", { class: "table-wrap" }, table); }
function card(title, big, sub, kpiIcon) {
  return h("section", { class: "card" },
    h("div", { class: "kpi-head" }, h("h2", { text: title }), kpiIcon ? h("span", { class: "kpi-icon" }, kpiIcon) : null),
    h("p", { class: "big", text: big }),
    sub ? h("p", { class: "sub", text: sub }) : null);
}

async function request(path, body) {
  const headers = {};
  if (key !== null) headers["X-Admin-Key"] = key;
  const init = { headers, cache: "no-store" };
  if (body !== undefined) { init.method = "POST"; headers["Content-Type"] = "application/json"; init.body = JSON.stringify(body); }
  try {
    const res = await fetch(BASE + path, init);
    let body = null;
    try { body = await res.json(); } catch (e) { body = null; }
    return { status: res.status, body };
  } catch (e) { return { status: 0, body: null }; }
}
function errorText(res) {
  if (res && res.body && typeof res.body.error === "string" && res.body.error) return res.body.error;
  if (!res || res.status === 0) return "Can't reach the gateway.";
  return "The gateway answered with status " + res.status + ".";
}
const editor = createEditor({ h, request, errorText, render, getData: () => data, reload: loadData, focus: name => { pendingFocus = name; } });
const backup = createBackup({ h, request, errorText, render, focus: name => { pendingFocus = name; }, fmtDate, editor });
const audit = createAudit({ h, request, errorText, render, focus: name => { pendingFocus = name; }, fmtDate, wrapTable, th });
const requests = createRequests({ h, request, errorText, render, focus: name => { pendingFocus = name; }, fmtTime, wrapTable, th, matches, envMatch });

function banners() {
  const out = [], cfg = data.config || {};
  if (stale) out.push(h("div", { class: "banner warn" }, h("p", { text: "Can't reach the gateway. Showing the data from " + fmtTime(updatedAt) + "." })));
  if (cfg.refused != null) {
    const problems = Array.isArray(cfg.refused.problems) ? cfg.refused.problems : [];
    out.push(h("div", { class: "banner danger" },
      h("p", { text: "The last change was refused at " + fmtDate(cfg.refused.at) + ". The gateway still uses the configuration from " + fmtDate(cfg.inUseSince) + "." }),
      problems.length ? h("ul", {}, ...problems.map(p => h("li", { text: String(p) }))) : null));
  }
  if (data.editing && data.editing.warning) out.push(h("div", { class: "banner warn" }, h("p", { text: data.editing.warning })));
  if (cfg.from === "copy") out.push(h("div", { class: "banner info" }, h("p", { text: "The gateway couldn't use the published version when it started, so it uses its own copy of version " + cfg.version + "." })));
  return out;
}

function overview() {
  const cfg = data.config || {}, services = data.services || [], routes = data.routes || [], redirects = data.redirects || [], clusters = data.clusters || [];
  const allBe = [];
  for (const c of clusters) for (const b of (c.backends || [])) allBe.push(b);
  const healthy = allBe.filter(b => b.health === "healthy").length, unhealthy = allBe.filter(b => b.health === "unhealthy").length, unknown = allBe.length - healthy - unhealthy;
  const total = agg(data.traffic || []);
  const cards = h("div", { class: "cards" },
    card("Services", String(services.length), null, NAV_ICONS.services()),
    card("Routes", String(routes.length), count(redirects.length, "redirect", "redirects"), NAV_ICONS.routes()),
    card("Backends", healthy + " / " + allBe.length, unhealthy + " unhealthy, " + unknown + " not used yet", icon([["rect", { x: 2, y: 2, width: 20, height: 8, rx: 2 }], ["rect", { x: 2, y: 14, width: 20, height: 8, rx: 2 }], ["line", { x1: 6, y1: 6, x2: 6.01, y2: 6 }], ["line", { x1: 6, y1: 18, x2: 6.01, y2: 18 }]])),
    card("Requests in 15 minutes", String(total.requests), total.failed + " failed", NAV_ICONS.requests()));
  const hosts = data.hosts || {};
  const hd = hosts.dev == null || hosts.dev === "" ? null : hosts.dev, hq = hosts.qa == null || hosts.qa === "" ? null : hosts.qa;
  const mode = hd == null && hq == null ? "Path (/dev/..., /qa/...)" : [hd, hq].filter(v => v != null).map(v => Array.isArray(v) ? v.join(", ") : String(v)).join(", ");
  const from = cfg.from === "storage" || cfg.from === "copy" ? "Version " + cfg.version : "The deployment";
  const config = h("section", { class: "panel" }, h("h2", { text: "Configuration" }),
    h("dl", { class: "kv" },
      h("dt", { text: "In use since" }), h("dd", { text: fmtDate(cfg.inUseSince) }),
      h("dt", { text: "Routes from" }), h("dd", { text: from }),
      h("dt", { text: "Mode" }), h("dd", { text: mode }),
      h("dt", { text: "Token checks" }), h("dd", { text: data.tokenChecks ? "on" : "off" }),
      h("dt", { text: "Instance" }), h("dd", { text: data.instance || "-" })));
  const items = [];
  for (const c of clusters) for (const b of (c.backends || [])) if (b.health === "unhealthy") items.push("Backend " + b.name + " of cluster " + c.id + " (" + b.address + ") is unhealthy.");
  for (const r of routes) {
    if (r.token === "notSetUp") items.push("Route " + r.id + " needs a token, but token checks aren't set up, so it always answers 401.");
    if (r.apiKey === "noClient") items.push("Route " + r.id + " needs an API key, but no client may use it.");
    const a = agg(trafficOf([r.id]));
    // A route that is turned off answers every request with 503, on purpose.
    if (a.failed > 0 && !r.disabled) items.push("Route " + r.id + ": " + a.failed + " of " + a.requests + " requests failed.");
  }
  const attention = h("section", { class: "panel" }, h("h2", { text: "Needs attention" }),
    items.length ? h("ul", { class: "attention" }, ...items.map(t => h("li", { text: t }))) : h("p", { text: "Nothing. All good." }));
  const ranked = routes.map(r => ({ r, a: agg(trafficOf([r.id])) })).sort((x, y) => y.a.requests - x.a.requests).slice(0, 5);
  const mostHead = h("tr", {}, th("Route"), th("Requests", true), th("Failed", true), th("p95", true));
  const mostRows = ranked.map(x => h("tr", {}, h("td", {}, h("code", { text: x.r.id })), h("td", { class: "num", text: String(x.a.requests) }), h("td", { class: "num", text: String(x.a.failed) }), h("td", { class: "num", text: fmtP95(x.a.p95) })));
  if (!mostRows.length) mostRows.push(emptyRow(4, "No routes."));
  const most = h("section", { class: "panel" }, h("h2", { text: "Most used routes" }), wrapTable(h("table", {}, h("thead", {}, mostHead), h("tbody", {}, ...mostRows))));
  return h("div", {}, cards, h("div", { class: "two" }, config, attention), most);
}

function servicesView() {
  const services = data.services || [];
  const on = editor.isOn();
  const list = services.filter(s => (env === "all" || !!(s.routes && s.routes[env])) && matches(s.name, s.path));
  const head = h("tr", {}, th("Service"), th("Path"), th("dev"), th("qa"), th("Rules"), th("Requests", true), th("Failed", true), th("p95", true),
    on ? h("th", { scope: "col" }, h("span", { class: "sr-only", text: "Actions" })) : null);
  const rows = list.map(s => {
    const dev = routeById(s.routes && s.routes.dev), qa = routeById(s.routes && s.routes.qa), a = agg(trafficOf(svcRouteIds(s)));
    const info = on ? editor.serviceInfo(s.name) : null;
    const row = h("tr", {},
      h("td", {}, h("code", { text: s.name }), info && info.badge ? h("span", { class: "badge state-badge", text: info.badge }) : null),
      h("td", {}, h("code", { text: s.path })), backendCell(dev), backendCell(qa), rulesTd(badgeList(dev, qa)),
      h("td", { class: "num", text: String(a.requests) }), h("td", { class: "num", text: String(a.failed) }), h("td", { class: "num", text: fmtP95(a.p95) }));
    if (on) row.append(editor.actionsCell(s.name, info && info.removed));
    return row;
  });
  if (on) for (const r of editor.newServiceRows(services.map(s => s.name))) rows.push(r);
  if (!rows.length) rows.push(emptyRow(on ? 9 : 8, services.length ? "Nothing matches the filter." : "No services."));
  const table = wrapTable(h("table", {}, h("thead", {}, head), h("tbody", {}, ...rows)));
  const reason = data.editing && !data.editing.isOn ? data.editing.reason : null;
  return h("div", {}, ...(on ? editor.servicesTop() : []), table, reason ? h("p", { class: "muted reason", text: reason }) : null);
}

function routesView() {
  const all = data.routes || [], base = all.filter(r => showServiceRoutes || r.service == null);
  const list = base.filter(r => envMatch(r.environment) && matches(r.id, r.path, r.service || ""));
  const head = h("tr", {}, th("Route"), th("Env"), th("Path"), th("Backends"), th("Rules"), th("Requests", true), th("Failed", true), th("p95", true));
  const rows = list.map(r => {
    const a = agg(trafficOf([r.id])), methods = r.methods && r.methods.length ? r.methods.join(", ") : null;
    return h("tr", {},
      h("td", {}, h("code", { text: r.id })), h("td", { text: r.environment || "both" }), h("td", {}, methods && h("span", { class: "methods", text: methods }), h("code", { text: pathCut(r.path) })),
      backendCell(r), rulesTd(badgesFor(r)),
      h("td", { class: "num", text: String(a.requests) }), h("td", { class: "num", text: String(a.failed) }), h("td", { class: "num", text: fmtP95(a.p95) }));
  });
  if (!rows.length) rows.push(emptyRow(8, base.length ? "Nothing matches the filter." : all.length ? "Only the routes of services." : "No routes."));
  const checkbox = h("div", { class: "toolbar" },
    h("label", { class: "check" },
      h("input", { type: "checkbox", checked: showServiceRoutes, "data-focus": "service-routes", onchange: e => { showServiceRoutes = e.target.checked; render(); } }),
      h("span", { text: "Also show the routes of services" })));
  const routeTable = wrapTable(h("table", {}, h("thead", {}, head), h("tbody", {}, ...rows)));
  const reds = data.redirects || [], redList = reds.filter(d => envMatch(redirectEnv(d)) && matches(d.id, d.path, d.target, d.host || ""));
  const redHead = h("tr", {}, th("Redirect"), th("Path"), th("Target"), th("Status", true), th("Query"));
  const redRows = redList.map(d => h("tr", {},
    h("td", {}, h("code", { text: d.id })), h("td", {}, h("code", { text: (d.host || "") + pathCut(d.path) })), h("td", {}, h("code", { text: pathCut(d.target) })),
    h("td", { class: "num", text: String(d.status) }), h("td", { text: d.keepQuery ? "kept" : "dropped" })));
  if (!redRows.length) redRows.push(emptyRow(5, reds.length ? "Nothing matches the filter." : "No redirects."));
  const redTable = wrapTable(h("table", {}, h("thead", {}, redHead), h("tbody", {}, ...redRows)));
  return h("div", {},
    h("section", { class: "panel" }, h("h2", { text: "Routes" }), checkbox, routeTable),
    h("section", { class: "panel" }, h("h2", { text: "Redirects" }), redTable));
}

function usage(n, limit) { return limit == null ? String(n) : n + " of " + limit; }
function clientsView() {
  const clients = data.clients || [], list = clients.filter(c => envMatch(c.environment) && matches(c.name));
  const head = h("tr", {}, th("Client"), th("Environment"), th("Routes"), th("This minute", true), th("Today", true));
  const rows = list.map(c => {
    const u = c.usage || { minute: 0, day: 0 }, routes = c.routes && c.routes.length ? c.routes.join(", ") : "all that need a key";
    return h("tr", {},
      h("td", {}, h("code", { text: c.name })), h("td", { text: c.environment || "both" }), h("td", { text: routes }),
      h("td", { class: "num", text: usage(u.minute, c.requestsPerMinute) }), h("td", { class: "num", text: usage(u.day, c.requestsPerDay) }));
  });
  if (!rows.length) rows.push(emptyRow(5, clients.length ? "Nothing matches the filter." : "No clients."));
  return wrapTable(h("table", {}, h("thead", {}, head), h("tbody", {}, ...rows)));
}

function filesBox(name) {
  const st = fileState[name], parts = [h("h2", { text: "Files of version " + name })];
  if (!st || st.loading) parts.push(h("p", { class: "muted", text: "Loading files." }));
  else if (st.error) parts.push(h("p", { class: "error-text", role: "alert", text: st.error }));
  else {
    const entries = st.files ? Object.entries(st.files) : [];
    if (!entries.length) parts.push(h("p", { class: "muted", text: "No files." }));
    for (const [fn, content] of entries) {
      const dk = name + "/" + fn;
      parts.push(h("details", { class: "file", open: openDetails.has(dk), ontoggle: e => { if (e.target.open) openDetails.add(dk); else openDetails.delete(dk); } },
        h("summary", { "data-focus": "file-" + dk }, h("code", { text: fn })),
        h("pre", { text: content == null ? "" : String(content) })));
    }
  }
  parts.push(h("button", { type: "button", "data-focus": "close-files", text: "Close", onclick: () => { pendingFocus = "files-" + openVersion; openVersion = null; render(); } }));
  return h("section", { class: "panel files" }, ...parts);
}

function versionsView() {
  const out = [...editor.versionsBanner(), backup.banner()];
  if (vstate.error) out.push(h("div", { class: "banner danger", role: "alert" }, h("p", { text: vstate.error })));
  if (!vstate.data) {
    if (vstate.loading) out.push(h("p", { class: "muted", text: "Loading versions." }));
    return h("div", {}, ...out);
  }
  if (vstate.data.isOn === false) {
    out.push(h("p", { text: "The routes come with the deployment. To publish versions without one, see 'Change routes without a deployment' in the README." }));
    return h("div", {}, ...out);
  }
  const versions = vstate.data.versions || [], current = vstate.data.current, cfg = data.config || {};
  const head = h("tr", {}, th("Version"), th("Published"), th("Note"), th("State"), h("th", { scope: "col" }, h("span", { class: "sr-only", text: "Files" })));
  const rows = versions.map(v => {
    let state = "", cls = null;
    if (v.name === cfg.version && cfg.from === "storage") state = "In use";
    else if (v.name === current && cfg.refused != null) { state = "Published, but refused"; cls = "red"; }
    else if (v.name === current) state = "Published, not in use yet";
    return h("tr", {},
      h("td", {}, h("code", { text: v.name })),
      h("td", { text: v.published ? fmtDate(v.published) : "unknown" }),
      h("td", { class: "note" }, v.note == null ? null : String(v.note)),
      h("td", {}, state ? h("span", { class: cls, text: state }) : null),
      h("td", { class: "actions" }, h("button", { type: "button", "data-focus": "files-" + v.name, text: "Show files", onclick: () => showFiles(v.name) }),
        backup.downloadButton(v.name),
        editor.isOn() && (v.name !== cfg.version || v.name !== current) ? editor.useVersionButton(v.name, current, loadVersions) : null));
  });
  if (!rows.length) rows.push(emptyRow(5, "No versions."));
  out.push(wrapTable(h("table", {}, h("thead", {}, head), h("tbody", {}, ...rows))));
  if (openVersion) out.push(filesBox(openVersion));
  return h("div", {}, ...out);
}

function navCount(id) {
  if (!data) return null;
  if (id === "changes") return editor.navCount();
  if (id === "overview") return null;
  if (id === "services") return (data.services || []).length;
  if (id === "routes") return (data.routes || []).length + (data.redirects || []).length;
  if (id === "clients") return (data.clients || []).length;
  return null;
}
function viewContent() {
  const v = activeView();
  if (v === "overview") return overview();
  if (v === "services") return servicesView();
  if (v === "routes") return routesView();
  if (v === "clients") return clientsView();
  if (v === "requests") return requests.view();
  if (v === "audit") return audit.view();
  if (v === "changes") return h("div", {}, backup.restorePanel(), editor.changesView());
  return versionsView();
}
function appView() {
  const nav = VIEWS.filter(([id]) => id !== "changes" || editor.isOn()).map(([id, label]) => {
    const count = navCount(id), active = id === activeView(), navIcon = NAV_ICONS[id] ? NAV_ICONS[id]() : null;
    return h("li", {}, h("a", { href: "#" + id, class: active ? "nav-link active" : "nav-link", "aria-current": active ? "page" : null, "data-focus": "nav-" + id },
      h("span", { class: "nav-link-left" }, navIcon, h("span", { text: label })),
      count == null ? null : h("span", { class: "count", text: String(count) })));
  });
  const sidebar = h("aside", { class: "sidebar" },
    h("div", { class: "brand-box" },
      brandLogo(false),
      h("div", {},
        h("p", { class: "brand", text: "Zion App Gateway" }),
        h("p", { class: "env", text: data.environment || "" }))),
    h("nav", { "aria-label": "Views" }, h("ul", { class: "nav-list" }, ...nav)));
  const filterBy = activeView() === "requests" ? "Filter by path or reference" : "Filter by name or path";
  const hasFilter = ["services", "routes", "clients", "requests"].includes(activeView());
  const top = h("header", { class: "topbar" },
    h("h1", { text: viewTitle() }),
    h("div", { class: "controls" },
      hasFilter && [h("label", { class: "sr-only", for: "filter", text: filterBy }),
      h("input", { id: "filter", class: "filter", type: "text", placeholder: filterBy, value: filter, "data-focus": "filter", oninput: e => { filter = e.target.value; render(); } }),
      h("label", { class: "sr-only", for: "env", text: "Environment" }),
      h("select", { id: "env", "data-focus": "env", onchange: e => { env = e.target.value; render(); } },
        ...ENVS.map(([v, label]) => h("option", { value: v, selected: env === v, text: label })))],
      h("span", { class: "updated" }, h("span", { class: stale ? "dot unhealthy" : "dot healthy", "aria-hidden": "true" }), h("span", { text: "Updated " + fmtTime(updatedAt) })),
      h("button", { type: "button", "data-focus": "theme", title: theme === "light" ? "Switch to dark theme" : "Switch to light theme", onclick: toggleTheme }, themeIcon(), h("span", { text: theme === "light" ? "Dark" : "Light" })),
      h("button", { type: "button", "data-focus": "refresh", onclick: onRefresh }, refreshIcon(), h("span", { text: "Refresh" })),
      key !== null ? editor.lockButton(lock) : null));
  const main = h("main", { id: "main", class: "main" }, ...banners(), viewContent());
  return h("div", { class: "layout" }, sidebar, h("div", { class: "content" }, top, main));
}

function signinView() {
  return h("main", { class: "signin" },
    h("section", { class: "card signin-card" },
      brandLogo(true),
      h("h1", { text: "Zion App Gateway" }),
      h("p", { class: "signin-sub", text: "Enter your admin key to manage routes, services, and traffic." }),
      h("form", { autocomplete: "off", onsubmit: submitKey },
        h("label", { for: "key", text: "Admin key" }),
        h("input", { id: "key", name: "key", type: "password", autocomplete: "off", "data-focus": "key" }),
        h("p", { class: "err", role: "alert", text: signinError }),
        h("button", { class: "primary", type: "submit", text: "Open" }))));
}
function fatalView() {
  return h("main", { class: "signin" }, h("section", { class: "card", role: "alert" }, h("p", { class: "error-text", text: fatal })));
}

function render(resetScroll) {
  const active = document.activeElement;
  const focusKey = pendingFocus || (active && active.getAttribute ? active.getAttribute("data-focus") : null);
  let selStart = null, selEnd = null;
  if (active && typeof active.selectionStart === "number") { selStart = active.selectionStart; selEnd = active.selectionEnd; }
  const sx = window.scrollX, sy = window.scrollY, boxes = () => [...root.querySelectorAll(".table-wrap, pre, textarea")];
  const inside = boxes().map(box => [box.scrollLeft, box.scrollTop]);
  const node = fatal ? fatalView() : !authed ? signinView() : appView();
  root.replaceChildren(node);
  if (focusKey) {
    const esc = window.CSS && window.CSS.escape ? window.CSS.escape(focusKey) : focusKey;
    const target = root.querySelector('[data-focus="' + esc + '"]');
    if (target && typeof target.focus === "function") {
      target.focus({ preventScroll: true });
      if (selStart != null && typeof target.setSelectionRange === "function") {
        try { target.setSelectionRange(selStart, selEnd); } catch (e) { /* ignore */ }
      }
    }
  }
  pendingFocus = null;
  if (resetScroll) { window.scrollTo(0, 0); return; }
  boxes().forEach((box, i) => { if (inside[i]) [box.scrollLeft, box.scrollTop] = inside[i]; });
  window.scrollTo(sx, sy);
}

function resetVersions() {
  vstate = { data: null, error: null, loading: false };
  fileState = {};
  openVersion = null;
  openDetails = new Set();
}
async function loadVersions() {
  if (!authed || vstate.loading) return;
  const vs = vstate;
  vs.loading = true;
  vs.error = null;
  if (!vs.data) render();
  const res = await request("/versions");
  if (!authed || vs !== vstate) return;
  vs.loading = false;
  if (res.status === 200 && res.body) vs.data = res.body;
  else vs.error = errorText(res);
  render();
}
async function showFiles(name) {
  const s = session;
  openVersion = name;
  const st = fileState[name];
  if (!st || st.error) {
    fileState[name] = { loading: true, error: null, files: null };
    render();
    const res = await request("/versions/" + encodeURIComponent(name));
    if (s !== session || !authed) return;
    if (res.status === 200 && res.body && res.body.files) fileState[name] = { loading: false, error: null, files: res.body.files };
    else fileState[name] = { loading: false, error: errorText(res), files: null };
  }
  render();
}
function configId() { const c = data.config; return c.version + " " + c.inUseSince + " " + (c.refused ? c.refused.at : ""); }
async function loadData() {
  if (loading || !authed) return;
  const s = session;
  loading = true;
  const before = configId();
  const res = await request("/data");
  if (s !== session) return;
  loading = false;
  lastFetchAt = Date.now();
  if (!authed) return;
  if (res.status === 200 && res.body) {
    data = res.body;
    updatedAt = snapshotTime(data);
    stale = false;
    render();
    if (configId() !== before) { loadVersions(); if (activeView() === "audit") audit.load(); }
    if (activeView() === "requests") requests.load();
    return;
  }
  if (res.status === 401) {
    lock();
    signinError = errorText(res);
    render();
    return;
  }
  stale = true;
  render();
}
function onRefresh() { loadVersions(); if (activeView() === "audit") audit.load(); if (activeView() === "requests") requests.load(); loadData(); }
async function submitKey(e) {
  e.preventDefault();
  const seq = ++submitSeq, input = root.querySelector("#key"), candidate = input ? input.value : "";
  key = candidate === "" ? null : candidate;
  signinError = "";
  const res = await request("/data");
  if (seq !== submitSeq) return;
  lastFetchAt = Date.now();
  if (res.status === 200 && res.body) {
    session += 1;
    data = res.body;
    authed = true;
    fatal = null;
    stale = false;
    loading = false;
    updatedAt = snapshotTime(data);
    resetVersions();
    audit.reset();
    backup.reset();
    requests.reset();
    editor.reset();
    render();
    if (activeView() === "versions") loadVersions();
    if (activeView() === "audit") audit.load();
    if (activeView() === "requests") requests.load();
    return;
  }
  key = null;
  if (res.status === 401) { signinError = errorText(res); pendingFocus = "key"; render(); return; }
  if (res.status === 403 || res.status === 404) { fatal = errorText(res); render(); return; }
  signinError = errorText(res);
  pendingFocus = "key";
  render();
}
function lock() {
  editor.reset();
  audit.reset();
  backup.reset();
  requests.reset();
  session += 1;
  key = null; data = null; authed = false; fatal = null; signinError = ""; stale = false; loading = false; updatedAt = null;
  resetVersions();
  pendingFocus = "key";
  render(true);
}
async function boot() {
  const res = await request("/data");
  lastFetchAt = Date.now();
  if (res.status === 200 && res.body) {
    data = res.body;
    authed = true;
    updatedAt = snapshotTime(data);
    render();
    if (activeView() === "versions") loadVersions();
    if (activeView() === "audit") audit.load();
    if (activeView() === "requests") requests.load();
  } else if (res.status === 401) {
    pendingFocus = "key";
    signinError = "";
    render();
  } else {
    fatal = errorText(res);
    render();
  }
}

window.addEventListener("hashchange", () => {
  const next = readView();
  if (next === view) return;
  view = next;
  editor.viewChanged();
  backup.reset();
  render(true);
  if (activeView() === "versions") loadVersions();
  if (activeView() === "audit") audit.load();
  if (activeView() === "requests") requests.load();
});
setInterval(() => {
  // A reload would clear the text somebody is about to copy.
  if (document.visibilityState === "visible" && getSelection().isCollapsed && authed && !loading && !fatal && !editor.typing()) loadData();
}, 30000);
document.addEventListener("visibilitychange", () => {
  if (document.visibilityState === "visible" && authed && !loading && !fatal && !editor.typing() && Date.now() - lastFetchAt >= 30000) loadData();
});
boot();
