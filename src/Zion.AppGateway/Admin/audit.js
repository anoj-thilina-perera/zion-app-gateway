import { diffBlock } from "/gateway/admin/editor.js";

const WHAT = { added: "Added", removed: "Removed", changed: "Changed" };
const SHOWN = 6;

export function createAudit({ h, request, errorText, render, focus, fmtDate, wrapTable, th }) {
  // Every request keeps the state it started with, so after a reset its answer changes nothing.
  let state = fresh();
  function fresh() {
    return { isOn: null, entries: [], hasMore: false, error: null, loading: false, loadingOlder: false, files: {}, open: null, openDetails: new Set() };
  }

  async function load() {
    const st = state;
    if (st.loading) return;
    st.loading = true;
    const res = await request("/audit");
    if (st !== state) return;
    st.loading = false;
    if (res.status !== 200 || !res.body) st.error = errorText(res);
    else {
      const { isOn, entries = [], hasMore = false } = res.body;
      st.error = null;
      st.isOn = isOn;
      // Older records that were loaded stay on the page until there's a new one.
      const isSame = st.entries.length > entries.length && entries.every((e, i) => e.id === st.entries[i].id);
      if (!isSame) { st.entries = entries; st.hasMore = hasMore; }
    }
    render();
  }

  async function loadOlder() {
    const st = state, before = st.entries;
    if (st.loadingOlder) return;
    st.loadingOlder = true;
    const res = await request("/audit?before=" + encodeURIComponent(before[before.length - 1].id));
    if (st !== state) return;
    st.loadingOlder = false;
    if (st.entries !== before) return;
    if (res.status === 200 && res.body && res.body.entries) { st.entries = before.concat(res.body.entries); st.hasMore = res.body.hasMore; st.error = null; }
    else st.error = errorText(res);
    render();
  }

  async function showLines(e) {
    const st = state, missing = [e.before, e.version].filter(name => !st.files[name] || st.files[name].error);
    st.open = e.id;
    for (const name of missing) st.files[name] = {};
    render();
    await Promise.all(missing.map(async name => {
      const res = await request("/versions/" + encodeURIComponent(name));
      st.files[name] = res.status === 200 && res.body && res.body.files ? { texts: res.body.files } : { error: errorText(res) };
    }));
    // Another record may be open by now, or none.
    if (st === state && missing.length) render();
  }
  function closeLines(e) {
    state.open = null;
    focus("lines-" + e.id);
    render();
  }

  function changeLine(c) {
    if (c.kind === "file") return h("div", { text: c.what === "layout" ? c.name + ": only comments or spaces" : (WHAT[c.what] || c.what) + " " + c.name });
    return h("div", {}, (WHAT[c.what] || c.what) + " " + c.kind + " " + c.name, c.kind === "service" ? null : h("span", { class: "muted", text: " " + c.file }));
  }
  function differences(e) {
    if (!e.changes) return h("span", { class: "muted", text: e.before ? "Can't be compared, because version " + e.before + " couldn't be read." : "It isn't known what was in use before." });
    if (!e.changes.length) return h("span", { class: "muted", text: "No differences" });
    const rest = e.changes.slice(SHOWN), opened = state.openDetails;
    return [...e.changes.slice(0, SHOWN).map(changeLine),
      rest.length ? h("details", { open: opened.has(e.id), ontoggle: ev => { if (ev.target.open) opened.add(e.id); else opened.delete(e.id); } },
        h("summary", { "data-focus": "more-" + e.id, text: rest.length + " more" }), ...rest.map(changeLine)) : null];
  }
  function what(e) {
    if (e.action === "published") return "Published " + e.version;
    if (e.action === "used") return "Switched " + (e.before ? "from " + e.before + " " : "") + "to " + e.version;
    return e.action + " " + e.version;
  }
  function row(e) {
    const when = h("td", { text: fmtDate(e.at) });
    if (e.isDamaged) return h("tr", {}, when, h("td", { colspan: 4 }, h("span", { class: "error-text", text: "This record can't be read. " }), h("code", { text: e.id })));
    return h("tr", {}, when, h("td", { text: e.who }),
      h("td", {}, what(e), e.note ? h("p", { class: "muted note", text: e.note }) : null),
      h("td", { class: "differences" }, differences(e)),
      h("td", { class: "actions" }, e.before ? h("button", { type: "button", "data-focus": "lines-" + e.id, text: "Show lines", onclick: () => showLines(e) }) : null));
  }

  // Right under its record, because the end of a long table is out of sight.
  function linesRow(e) {
    const files = [state.files[e.before], state.files[e.version]], failed = files.find(f => f.error);
    return h("tr", {}, h("td", { colspan: 5, class: "lines" },
      h("h2", { text: "Version " + e.before + " → " + e.version }),
      failed ? h("p", { class: "error-text", role: "alert", text: failed.error })
        : files.every(f => f.texts) ? lines(files[0].texts, files[1].texts)
        : h("p", { class: "muted", text: "Loading the files." }),
      h("button", { type: "button", "data-focus": "close-lines", text: "Close", onclick: () => closeLines(e) })));
  }
  function lines(before, after) {
    const names = [...new Set([...Object.keys(before), ...Object.keys(after)])].filter(name => before[name] !== after[name]);
    return names.length ? names.map(name => diffBlock(h, name, before[name], after[name])) : h("p", { class: "muted", text: "The files are the same." });
  }

  function view() {
    const st = state;
    const error = st.error ? h("div", { class: "banner danger", role: "alert" }, h("p", { text: st.error })) : null;
    if (st.isOn === null) return h("div", {}, error || h("p", { class: "muted", text: "Loading the audit log." }));
    if (!st.isOn) return h("div", {}, error, h("p", { text: "Changes are recorded only when the routes come from a folder with versions. See 'Change routes without a deployment' in the README." }));
    if (!st.entries.length) return h("div", {}, error, h("p", { text: "Nothing is recorded yet. Every published version and every switch to another version gets a record here." }));
    const head = h("tr", {}, th("When"), th("Who"), th("What"), th("Differences"), h("th", { scope: "col" }, h("span", { class: "sr-only", text: "Lines" })));
    const rows = st.entries.flatMap(e => [row(e), st.open === e.id ? linesRow(e) : null]);
    return h("div", {}, error, wrapTable(h("table", {}, h("thead", {}, head), h("tbody", {}, ...rows))),
      st.hasMore ? h("button", { class: "older", type: "button", "data-focus": "older", text: "Show older records", onclick: loadOlder }) : null);
  }

  return { view, load, reset() { state = fresh(); } };
}
